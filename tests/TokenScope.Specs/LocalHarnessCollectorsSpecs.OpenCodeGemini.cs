using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Harnesses;
using TokenScope.Core.Harnesses.Collectors;

internal static partial class LocalHarnessCollectorsSpecs
{
    public static async Task OpenCodeAndGeminiAsync()
    {
        await NativeLedgerSpecs.RunAsync(NativeLedgerSpecs.OpenCodeFullModelLineageAndT3AttributionAsync);
        await NativeLedgerSpecs.RunAsync(NativeLedgerSpecs.OpenCodeIncrementalAndTruncationAsync);
        await NativeLedgerSpecs.RunAsync(NativeLedgerSpecs.OpenCodeTerminalRowsAndStreamingGapsAsync);
        await NativeLedgerSpecs.RunAsync(NativeLedgerSpecs.GeminiStreamingParseAndIncrementalAsync);
        await NativeLedgerSpecs.RunAsync(NativeLedgerSpecs.GeminiMissingIdAcrossSessionsAndReplayAsync);
        await NativeLedgerSpecs.RunAsync(NativeLedgerSpecs.GeminiJsonlLedgerAsync);
        await NativeLedgerSpecs.RunAsync(NativeLedgerSpecs.GeminiSubagentsAsync);
        await NativeLedgerSpecs.RunAsync(NativeLedgerSpecs.GeminiSubagentLinksAsync);
        await NativeLedgerSpecs.RunAsync(NativeLedgerSpecs.GeminiJsonlUpdatesAsync);
        await NativeLedgerSpecs.RunAsync(NativeLedgerSpecs.GeminiJsonlTailAsync);
        await NativeLedgerSpecs.RunAsync(NativeLedgerSpecs.SourceFileTieringSevenContractsAsync);
    }

    private static class NativeLedgerSpecs
    {
        private static void Expect(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }

        internal static async Task RunAsync(Func<string, CountingStore, HarnessDiscoveryContext, Task> test)
        {
            var root = Path.Combine(Path.GetTempPath(), "tokenscope-r48-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                var path = Path.Combine(root, "tokenscope.db");
                using var anchor = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
                anchor.Open();
                using (var command = anchor.CreateCommand())
                {
                    command.CommandText = "PRAGMA journal_mode=WAL;";
                    command.ExecuteScalar();
                }
                var store = new CountingStore(new HarnessUsageStore(path));
                await store.EnsureSchemaAsync();
                await test(root, store, new(DateTimeOffset.UtcNow, root, null, null, [], [], new HashSet<string>()));
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                Directory.Delete(root, true);
            }
        }

        private static void Execute(string db, string sql, params (string Name, object Value)[] parameters)
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db, Pooling = false }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
            command.ExecuteNonQuery();
        }

        private static void CreateOpenCode(string db) => Execute(db, """
            CREATE TABLE session_v2(id TEXT PRIMARY KEY, parent_id TEXT, time_updated INTEGER);
            CREATE TABLE session_message(session_id TEXT, type TEXT, seq INTEGER, time_updated INTEGER, data TEXT, time_created INTEGER);
            CREATE INDEX by_session ON session_message(session_id,type,seq);
            INSERT INTO session_v2 VALUES ('root',NULL,1);
            """);

        private static void Message(string db, string session, int seq, string model = "deepseek-chat",
            string? provider = "deepseek", long? completed = 1797760800000)
        {
            var json = JsonSerializer.Serialize(new
            {
                id = $"{session}-{seq}",
                time = new { completed },
                model = new { id = model, providerID = provider },
                providerID = provider == "openrouter" ? "openrouter" : null,
                tokens = new { input = 1, output = 2, reasoning = 4, cache = new { read = 3, write = 5 } },
                cost = 0.0123m
            });
            Execute(db, """
                INSERT INTO session_message VALUES ($id,'assistant',$seq,1,$data,1);
                UPDATE session_v2 SET time_updated=time_updated+1 WHERE id=$id;
                """, ("$id", session), ("$seq", seq), ("$data", json));
        }

        private static OpenCodeStandaloneCollector OpenCode(string db, string root) => new(new()
        {
            DatabasePathOverride = db, ReadEnvironmentOverrides = false, T3HomeOverrides = [root]
        });

        private static async Task ExpectDisabledAsync(IHarnessCollector collector, HarnessDiscoveryContext discovery)
        {
            var disabled = discovery with { DisabledHarnesses = new HashSet<string> { collector.HarnessId } };
            Expect(await collector.ProbeAsync(disabled) is { InstallState: HarnessInstallState.Disabled, RootLocatorHash: null },
                $"A direct probe of disabled {collector.HarnessId} must skip source discovery.");
        }

        private static async Task EmptyPassesAsync(IHarnessCollector collector, HarnessCollectContext context, CountingStore store)
        {
            var calls = (store.EventWrites, store.CheckpointWrites, store.CheckpointReads);
            var wal = store.Inner.DatabasePath + "-wal";
            var bytes = new FileInfo(wal).Length;
            var opens = (collector as OpenCodeStandaloneCollector)?.SqliteOpenCount;
            for (var i = 0; i < 60; ++i)
            {
                var result = await collector.CollectOnceAsync(context);
                Expect(result is { EventsRead: 0, CheckpointsUpdated: 0, ErrorCode: null }, "An unchanged source produced work.");
            }
            Expect(calls == (store.EventWrites, store.CheckpointWrites, store.CheckpointReads) &&
                bytes > 0 && new FileInfo(wal).Length == bytes, "Empty passes touched the store or grew its WAL.");
            Expect(opens == (collector as OpenCodeStandaloneCollector)?.SqliteOpenCount, "Reopened unchanged external SQLite files.");
        }

        internal static async Task OpenCodeFullModelLineageAndT3AttributionAsync(string root, CountingStore store, HarnessDiscoveryContext discovery)
        {
            var db = Path.Combine(root, "opencode.db");
            await using var collector = OpenCode(db, root);
            var absent = await collector.ProbeAsync(discovery);
            Expect(absent is { InstallState: HarnessInstallState.NotInstalled, RootLocatorHash: null, ErrorCode: null },
                "An absent OpenCode database was reported as installed.");
            await collector.CollectOnceAsync(new(discovery.NowUtc, store, discovery, absent));
            Expect(store.CheckpointReads == 0 && store.EventWrites == 0 && store.CheckpointWrites == 0, "Absent probe touched the store.");

            CreateOpenCode(db);
            await ExpectDisabledAsync(collector, discovery);
            Execute(db, """
                INSERT INTO session_v2 VALUES ('child','root',1), ('t3sess',NULL,1), ('standalone',NULL,1);
                INSERT INTO session_message VALUES ('root','user',0,1,'{}',1);
                """);
            Message(db, "root", 1);
            Message(db, "root", 2, "claude-sonnet-4", "openrouter");
            Message(db, "root", 3, "gpt-4.1", "openai");
            Message(db, "root", 4, completed: null);
            Message(db, "child", 1);
            Message(db, "t3sess", 1);
            Message(db, "standalone", 1, "gemini-2.5-pro", null);
            var t3 = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "userdata")).FullName, "statev2.sqlite");
            Execute(t3, """
                CREATE TABLE orchestration_v2_projection_provider_threads(driver TEXT, payload_json TEXT);
                INSERT INTO orchestration_v2_projection_provider_threads VALUES
                  ('opencode','{"nativeThreadRef":{"nativeId":"t3sess"}}'),
                  ('codex','{"nativeThreadRef":{"nativeId":"root"}}'), ('opencode','{');
                """);
            var probe = await collector.ProbeAsync(discovery);
            Expect(probe.InstanceSlot == "windows" && probe.RootLocatorHash == HarnessFingerprints.HashLocator(db)
                && collector.SqliteOpenCount == 0, "OpenCode probe must only stat the database.");
            var context = new HarnessCollectContext(discovery.NowUtc, store, discovery, probe);
            var result = await collector.CollectOnceAsync(context);
            Expect(result is { EventsRead: 6, EventsInserted: 6, ErrorCode: null } && store.EventWrites == 1 &&
                store.CheckpointWrites == 0 && collector.SqliteOpenCount == 2, "OpenCode initial batch or checkpoint timing changed.");
            var rows = store.LastBatch;
            var deepSeek = rows.Single(e => e.EventKey == "oc:windows:root:1");
            Expect(deepSeek.Tokens == new HarnessTokenBreakdown(1, 3, 5, 0, 6, 4) && deepSeek.TotalTokens == 15
                && deepSeek.BillingProviderId == BillingProviderIds.DeepSeek && deepSeek.CostUsd == 0.0123m &&
                deepSeek.RootSessionId is null && deepSeek.HarnessId == HarnessIds.OpenCode, "DeepSeek accounting changed.");
            Expect(rows.Any(e => e.ModelRaw == "claude-sonnet-4" && e.BillingProviderId == BillingProviderIds.OpenRouter)
                && rows.Any(e => e.ModelRaw == "gpt-4.1" && e.BillingProviderId == BillingProviderIds.OpenAi)
                && rows.Any(e => e.SessionId == "standalone" && e.ModelRaw == "gemini-2.5-pro" &&
                    e.BillingProviderId == BillingProviderIds.Google && e.HarnessId == HarnessIds.OpenCode), "Lost model or billing provider.");
            Expect(rows.All(e => !e.EventKey.Contains(root, StringComparison.OrdinalIgnoreCase) && e.SourceLocatorHash.Length == 64
                && e.QuotaPoolRef is null && e.ResponseId is null && e.Exactness == HarnessExactness.Exact), "Invalid source identity.");
            Expect(rows.Single(e => e.SessionId == "child") is { ParentSessionId: "root", RootSessionId: "root" } &&
                rows.Single(e => e.SessionId == "t3sess") is { HarnessId: HarnessIds.T3Code, InnerHarnessId: HarnessIds.OpenCode,
                    HarnessSourceTier: HarnessSourceTier.NativeResponseLedger }, "Incorrect OpenCode lineage or wrapper attribution.");
            await CheckOverviewAsync(store, 15, 75);
            await EmptyPassesAsync(collector, context, store);
            var flushed = await collector.CollectOnceAsync(context with { NowUtc = context.NowUtc.AddSeconds(30) });
            Expect(flushed.CheckpointsUpdated == 1 && store.CheckpointWrites == 1, "OpenCode checkpoint was not coalesced.");

            Execute(t3, """
                INSERT INTO orchestration_v2_projection_provider_threads VALUES ('opencode','{"nativeThreadRef":{"nativeId":"root"}}');
                """);
            var moved = await collector.CollectOnceAsync(context with { NowUtc = context.NowUtc.AddSeconds(31) });
            var keys = rows.Where(e => e.SessionId is "root" or "child").Select(e => e.EventKey).ToHashSet();
            Expect(moved is { EventsRead: 4, EventsInserted: 0 } && keys.SetEquals(store.LastBatch.Select(e => e.EventKey)) &&
                store.LastBatch.All(e => e.HarnessId == HarnessIds.T3Code && e.InnerHarnessId == HarnessIds.OpenCode),
                "Changed T3 links must replay only affected keys, including descendants.");
            await CheckOverviewAsync(store, 75, 15);
            Execute(t3, "DELETE FROM orchestration_v2_projection_provider_threads WHERE payload_json LIKE '%root%';");
            var detached = await collector.CollectOnceAsync(context with { NowUtc = context.NowUtc.AddSeconds(32) });
            // PR-1 preserves established wrapper attribution on disk when replaying a raw inner event.
            Expect(detached is { EventsRead: 4, EventsInserted: 0 } && keys.SetEquals(store.LastBatch.Select(e => e.EventKey))
                && store.LastBatch.All(e => e.HarnessId == HarnessIds.OpenCode && e.InnerHarnessId is null),
                "Removed T3 links did not replay the original native identities.");
        }

        private static async Task CheckOverviewAsync(CountingStore store, long t3, long standalone)
        {
            var overview = await store.Inner.GetUsageOverviewAsync();
            Expect(overview.IsExactConserved && overview.ActiveEventCount == 6 &&
                overview.GlobalExactTokens.TotalTokens == t3 + standalone &&
                overview.ByHarness.Single(r => r.HarnessId == HarnessIds.T3Code).ExactTokens.TotalTokens == t3 &&
                overview.ByHarness.Single(r => r.HarnessId == HarnessIds.OpenCode).ExactTokens.TotalTokens == standalone,
                "T3/OpenCode attribution changed the exact total.");
        }

        internal static async Task OpenCodeIncrementalAndTruncationAsync(string root, CountingStore store, HarnessDiscoveryContext discovery)
        {
            var db = Path.Combine(root, "opencode.db");
            CreateOpenCode(db);
            Message(db, "root", 1);
            Message(db, "root", 2, completed: null);
            Message(db, "root", 3, completed: -1);
            Execute(db, """
                INSERT INTO session_message VALUES ('root','assistant',4,1,'{"time":{"completed":1000}}',1);
                INSERT INTO session_message VALUES ('root','assistant',5,1,'{"time":{"completed":"123"},"tokens":{"input":1}}',1);
                """);
            var first = OpenCode(db, root);
            var context = new HarnessCollectContext(discovery.NowUtc, store, discovery, await first.ProbeAsync(discovery));
            await using (first)
            {
                Expect((await first.CollectOnceAsync(context)).EventsRead == 1 && first.SkippedRows == 1,
                    "Streaming, invalid timestamp or tokenless rows were counted.");
                Message(db, "root", 6);
                var appended = await first.CollectOnceAsync(context);
                Expect(appended is { EventsRead: 1, EventsInserted: 1 } && store.LastBatch.Single().SourcePosition == "seq:6" &&
                    first.SqliteOpenCount == 2, "Append replayed finalized OpenCode history.");
            }
            Expect(store.CheckpointWrites == 1 && await store.Inner.GetCheckpointAsync(HarnessIds.OpenCode, db)
                is { Completed: true, RecordsSeen: 2, ByteOffset: 0 }, "Dispose did not save the OpenCode cursor.");
            await using var collector = OpenCode(db, root);
            Expect((await collector.CollectOnceAsync(context)).EventsRead == 0, "OpenCode did not restore the saved cursor.");
            Execute(db, """
                UPDATE session_message SET data=json_set(data,'$.time.completed',1797760800000) WHERE seq=2;
                """);
            Expect((await collector.CollectOnceAsync(context)) is { EventsRead: 1, EventsInserted: 1 }
                && store.LastBatch.Single().SourcePosition == "seq:2", "A pending row finalized in place was lost.");
            File.Delete(db);
            Expect((await collector.CollectOnceAsync(context)).EventsRead == 0, "Missing OpenCode database emitted usage.");
            CreateOpenCode(db);
            Execute(db, "INSERT INTO session_v2 VALUES ('other',NULL,1),('a','b',1),('b','a',1);");
            Message(db, "root", 1);
            Message(db, "other", 1);
            Message(db, "a", 1);
            var replaced = await collector.CollectOnceAsync(context);
            Expect(replaced is { EventsRead: 3, EventsInserted: 2 } && store.LastBatch.Single(e => e.SessionId == "a").RootSessionId is null
                && (await store.Inner.GetUsageOverviewAsync()).ActiveEventCount == 5, "Replacement or cyclic lineage lost or duplicated history.");

            Execute(db, """
                WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<70)
                INSERT INTO session_v2 SELECT 'session-' || i,NULL,1 FROM n;
                """);
            await collector.CollectOnceAsync(context);
            Expect(collector.CachedSessionCount == 64, "OpenCode session cache exceeded its limit.");
            var writes = store.EventWrites;
            foreach (var ddl in new[] { "DROP TABLE session_message;", "CREATE TABLE session_message(session_id,type,seq,time_updated,time_created);" })
            {
                Execute(db, ddl);
                var opens = collector.SqliteOpenCount;
                for (var pass = 0; pass < 2; pass++)
                    Expect(await collector.CollectOnceAsync(context) is { EventsRead: 0, ErrorCode: "unsupported_schema" },
                        "Unknown OpenCode schema must be explicit.");
                Expect(collector.SqliteOpenCount == opens + 1 && store.EventWrites == writes,
                    "Repeated schema failure reopened the database or wrote a fabricated event.");
            }
            File.Delete(db);
        }

        internal static async Task OpenCodeTerminalRowsAndStreamingGapsAsync(string root, CountingStore store, HarnessDiscoveryContext discovery)
        {
            var db = Path.Combine(root, "opencode.db");
            CreateOpenCode(db);
            Execute(db, """
                WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<70)
                INSERT INTO session_message SELECT 'root','assistant',i,1,'{"time":{"completed":1000}}',1 FROM n;
                INSERT INTO session_message VALUES
                  ('root','assistant',71,1,'{"time":{"completed":1000},"tokens":{"input":0,"output":0}}',1),
                  ('root','assistant',72,1,'{"time":{"completed":-1},"tokens":{"input":1}}',1),
                  ('root','assistant',73,1,'{"time":{"completed":"123"},"tokens":{"input":1}}',1),
                  ('root','assistant',74,1,'{',1),
                  ('root','assistant',75,1,'{}',1),
                  ('root','assistant',76,1,'{"time":{"completed":null}}',1);
                """);
            Message(db, "root", 77);
            await using var collector = OpenCode(db, root);
            var context = new HarnessCollectContext(discovery.NowUtc, store, discovery, await collector.ProbeAsync(discovery));
            Expect(await collector.CollectOnceAsync(context) is { EventsRead: 1, EventsInserted: 1, ErrorCode: null }
                && collector.SkippedRows == 71 && store.LastBatch.Single().SourcePosition == "seq:77",
                "Finalized tokenless rows must be skipped once, even beyond the pending limit.");

            Message(db, "root", 78);
            var appended = await collector.CollectOnceAsync(context with { NowUtc = context.NowUtc.AddSeconds(30) });
            Expect(appended is { EventsRead: 1, EventsInserted: 1, CheckpointsUpdated: 1 } && collector.SkippedRows == 71
                && store.LastBatch.Single().SourcePosition == "seq:78", "Terminal rows stalled the cursor or replayed history.");
            var saved = await store.Inner.GetCheckpointAsync(HarnessIds.OpenCode, db);
            using var cursor = JsonDocument.Parse(saved?.CursorToken ?? throw new InvalidOperationException("Missing OpenCode cursor."));
            var session = cursor.RootElement.GetProperty("root");
            Expect(session.GetProperty("q").GetInt64() == 78
                && session.GetProperty("p").EnumerateArray().Select(row => row.GetInt64()).SequenceEqual(new long[] { 74, 75, 76 }),
                "Only incomplete JSON and missing or null completion times should remain pending.");

            Execute(db, """
                UPDATE session_message SET data='{"time":{"completed":1001},"tokens":{"input":1}}' WHERE seq BETWEEN 74 AND 76;
                """);
            Expect(await collector.CollectOnceAsync(context with { NowUtc = context.NowUtc.AddSeconds(31) })
                is { EventsRead: 3, EventsInserted: 3 } && collector.SkippedRows == 71,
                "In-place completions below the high-water mark must still be collected exactly once.");
        }

        private static string GeminiResponse(string id) => """
            {"type":"gemini","id":"@id","timestamp":"2026-12-20T10:00:00Z","model":"gemini-2.5-pro","tokens":{"input":100,"cached":20,"output":30,"thoughts":5,"tool":4,"total":139}}
            """.Replace("@id", id, StringComparison.Ordinal);

        private static string Snapshot(params string[] messages) => "{\"messages\":[" + string.Join(",", messages) + "]}";

        private static void WriteChat(string path, params string[] ids) =>
            File.WriteAllText(path, Snapshot(ids.Select(GeminiResponse).ToArray()));

        private static void WriteLargeChat(string path)
        {
            using var writer = new StreamWriter(path, append: false, new UTF8Encoding(false));
            static void Body(StreamWriter target, char value, int mebibytes)
            {
                var block = new string(value, 16 * 1024);
                for (var i = 0; i < mebibytes * 64; i++) target.Write(block);
            }

            writer.Write("{\"messages\":[{\"type\":\"user\",\"content\":\"");
            Body(writer, 'a', 4);
            writer.Write("\\\"\\\\\\u00a9\",\"displayContent\":[{\"text\":\"");
            Body(writer, 'b', 3);
            writer.Write("\"}],\"toolCalls\":[{\"args\":{\"text\":\"");
            Body(writer, 'c', 3);
            writer.Write("\"}}]},");
            writer.Write(GeminiResponse("resp-1"));
            writer.Write(""",{"type":"gemini","timestamp":"2026-12-20T10:00:00Z","tokens":{"total":99}}]}""");
        }

        private static void StreamingBudget(string path)
        {
            const int mib = 1024 * 1024;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 0);
            Expect(stream.Length >= 10 * mib, "Large Gemini fixture is below the allocation test size.");
            GeminiUsageRecord? observed = null;
            void OnRecord(GeminiUsageRecord record) => observed = record;
            GeminiCliCollector.ParseSession(stream, "session-abc", OnRecord);
            stream.Position = 0;
            observed = null;
            var before = GC.GetAllocatedBytesForCurrentThread();
            var result = GeminiCliCollector.ParseSession(stream, "session-abc", OnRecord);
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Expect(allocated < mib, $"Gemini allocated {allocated} bytes for a 10 MiB snapshot.");
            Expect(result is { Completed: true, RecordsSeen: 1, Skipped: 1 } &&
                observed is { MessageId: "resp-1", ResponseId: "resp-1", Ordinal: 1, TotalTokens: 139, Exact: true },
                "Gemini parser lost its place inside a large, escaped or nested body.");

            // After the opening quote the skipper has 32 KiB - 1 bytes per block.
            // End the first large string at the next block's first byte, then keep reading.
            var boundary = Snapshot("{\"content\":\"" + new string('x', 32 * 1024 - 1) +
                "\",\"displayContent\":\"" + new string('y', 40 * 1024) + "\"}", GeminiResponse("boundary"));
            using var blocks = new MemoryStream(Encoding.UTF8.GetBytes(boundary));
            var edge = GeminiCliCollector.ParseSession(blocks, "session-abc", OnRecord);
            Expect(edge is { Completed: true, RecordsSeen: 1 } && observed?.MessageId == "boundary",
                "A closing quote on a block boundary signaled a premature EOF.");

            const string partial = """
                {"messages":[{"type":"Gemini","tokens":{"input":1},"timestamp":"2026-12-20T10:00:00Z"},
                 {"tokens":{"input":1,"cached":3,"output":2,"thoughts":4,"tool":1,"total":99},
                  "timestamp":"2026-12-20T10:00:00Z","type":"gemini"},
                 {"type":"gemini","timestamp":"broken","tokens":{"input":8}}]}
                """;
            using var small = new MemoryStream(Encoding.UTF8.GetBytes(partial));
            var parsed = GeminiCliCollector.ParseSession(small, "session-abc", OnRecord);
            Expect(parsed.RecordsSeen == 1 && observed is { MessageId: "1", ResponseId: null, FreshInput: 0, CachedInput: 3,
                OutputTokens: 7, ReasoningOutput: 4, TotalTokens: 10, Exact: false },
                "Missing ID, invalid timestamp, case-sensitive type or total mismatch handling changed.");
        }

        internal static async Task GeminiStreamingParseAndIncrementalAsync(string root, CountingStore store, HarnessDiscoveryContext discovery)
        {
            var tmp = Path.Combine(root, ".gemini", "tmp");
            var chats = Directory.CreateDirectory(Path.Combine(tmp, "proj", "chats")).FullName;
            var path = Path.Combine(chats, "session-abc.json");
            WriteLargeChat(path);
            StreamingBudget(path);

            var options = new GeminiCliCollectorOptions { ReadEnvironmentOverrides = false, MonotonicMilliseconds = static () => 1_000 };
            var collector = new GeminiCliCollector(options);
            await ExpectDisabledAsync(collector, discovery);
            var probe = await collector.ProbeAsync(discovery);
            Expect(probe.RootLocatorHash == HarnessFingerprints.HashLocator(tmp) && collector.DirectoryScanCount == 0,
                "Gemini probe enumerated the root or selected the wrong directory.");
            var context = new HarnessCollectContext(discovery.NowUtc, store, discovery, probe);
            await using (collector)
            {
                var result = await collector.CollectOnceAsync(context);
                Expect(result is { EventsRead: 1, EventsInserted: 1, ErrorCode: null } && collector.SkippedMessages == 1,
                    "Gemini emitted a user message or tokenless response.");
                var first = store.LastBatch.Single();
                Expect(first is { SessionId: "session-abc", ResponseId: "resp-1", TurnId: "resp-1",
                    HarnessId: HarnessIds.GeminiCli, BillingProviderId: BillingProviderIds.Google,
                    BillingMode: BillingMode.Unknown, Exactness: HarnessExactness.Exact, TotalTokens: 139,
                    SourcePosition: "msg:1", HarnessSourceTier: HarnessSourceTier.NativeResponseLedger } &&
                    first.Tokens == new HarnessTokenBreakdown(80, 20, 0, 0, 39, 5) &&
                    first.ObservedAt == new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero), "Gemini component mapping changed.");
                await EmptyPassesAsync(collector, context, store);
                using (var append = File.OpenWrite(path))
                {
                    append.Seek(-2, SeekOrigin.End);
                    append.Write(Encoding.UTF8.GetBytes("," + GeminiResponse("resp-2") + "]}"));
                }
                var appended = await collector.CollectOnceAsync(context with { NowUtc = context.NowUtc.AddSeconds(29) });
                Expect(appended is { EventsRead: 1, EventsInserted: 1 } && store.LastBatch.Single().ResponseId == "resp-2"
                    && store.CheckpointWrites == 0, "Appending a Gemini response replayed earlier messages or flushed early.");
                var flushed = await collector.CollectOnceAsync(context with { NowUtc = context.NowUtc.AddSeconds(30) });
                var saved = await store.Inner.GetCheckpointAsync(HarnessIds.GeminiCli, path);
                Expect(flushed.CheckpointsUpdated == 1 && store.CheckpointWrites == 1 &&
                    saved is { Completed: true, RecordsSeen: 2, CursorToken: "count:2:last:resp-2", FileIdentity: not null } &&
                    saved.FileIdentity.StartsWith("v1:", StringComparison.Ordinal) && saved.ByteOffset == new FileInfo(path).Length,
                    "Gemini checkpoint does not represent the last complete snapshot.");
                context = context with { NowUtc = context.NowUtc.AddSeconds(31) };
                WriteChat(path, "resp-1");
                var shorter = await collector.CollectOnceAsync(context);
                Expect(shorter is { EventsRead: 1, EventsInserted: 0 } && store.LastBatch.Single().EventKey == first.EventKey,
                    "Shrinking a Gemini session must reset the cursor without double counting.");
                var overview = await store.Inner.GetUsageOverviewAsync();
                Expect(overview.IsExactConserved && overview.GlobalExactTokens.TotalTokens == 278, "Gemini history changed after truncation.");
                var writes = store.EventWrites;
                File.WriteAllText(path, Snapshot(GeminiResponse("resp-3"))[..^1]);
                var broken = await collector.CollectOnceAsync(context with { FullScan = true });
                Expect(broken is { EventsRead: 0, ErrorCode: "invalid_json" } && collector.IsUnfinished(path) &&
                    store.EventWrites == writes && collector.CachedSessionCount == 1, "A torn snapshot advanced the Gemini cursor.");
                var scans = collector.DirectoryScanCount;
                WriteChat(path, "resp-1", "resp-3");
                var repaired = await collector.CollectOnceAsync(context);
                Expect(collector.DirectoryScanCount == scans + 1 && !collector.IsUnfinished(path) &&
                    repaired is { EventsRead: 1, EventsInserted: 1 }, "Gemini did not retry a torn snapshot from the last good cursor.");

                var stamp = File.GetLastWriteTimeUtc(path);
                WriteChat(path, "resp-4", "resp-5");
                File.SetLastWriteTimeUtc(path, stamp);
                Expect(await collector.CollectOnceAsync(context) is { EventsRead: 2, EventsInserted: 2 },
                    "Changed head/tail fingerprints were ignored for a same-size, same-time replacement.");
            }
            Expect(store.CheckpointWrites == 2, "Gemini shutdown did not coalesce pending checkpoints.");
            await using var restarted = new GeminiCliCollector(options);
            Expect((await restarted.CollectOnceAsync(context)).EventsRead == 0, "Gemini checkpoint was ignored after restart.");
            WriteChat(path, "resp-4", "resp-5", "resp-6");
            Expect((await restarted.CollectOnceAsync(context)).EventsRead == 1 && store.LastBatch.Single().ResponseId == "resp-6",
                "Appending to a restored snapshot replayed the checkpointed prefix.");
            WriteChat(path, "resp-7", "resp-5", "resp-6", "resp-8");
            Expect(await restarted.CollectOnceAsync(context) is { EventsRead: 4, EventsInserted: 2 },
                "A replacement that preserved the boundary ID must still reset the prefix on a fingerprint mismatch.");
        }

        private static string GeminiSnapshotDocument(string sessionId, string projectHash, params string[] messages) =>
            "{\"sessionId\":\"" + sessionId + "\",\"projectHash\":\"" + projectHash + "\",\"startTime\":\"2026-12-20T10:00:00Z\",\"messages\":["
            + string.Join(",", messages) + "]}";

        internal static async Task GeminiMissingIdAcrossSessionsAndReplayAsync(
            string root, CountingStore store, HarnessDiscoveryContext discovery)
        {
            const string msg11NoId =
                """{"type":"gemini","timestamp":"2026-12-20T10:00:00Z","model":"gemini-2.5-pro","content":"ok","tokens":{"input":7,"cached":2,"output":2,"thoughts":1,"tool":1,"total":11}}""";
            const string msg23NoId =
                """{"type":"gemini","timestamp":"2026-12-20T10:01:00Z","model":"gemini-2.5-pro","content":"ok","tokens":{"input":16,"cached":4,"output":5,"thoughts":2,"tool":0,"total":23}}""";
            const string msg23BlankId =
                """{"type":"gemini","id":"   ","timestamp":"2026-12-20T10:01:00Z","model":"gemini-2.5-pro","content":"ok","tokens":{"input":16,"cached":4,"output":5,"thoughts":2,"tool":0,"total":23}}""";
            const string msg5NoId =
                """{"type":"gemini","timestamp":"2026-12-20T10:02:00Z","model":"gemini-2.5-pro","content":"more","tokens":{"input":3,"cached":0,"output":2,"thoughts":0,"tool":0,"total":5}}""";
            const string msgDupRealId =
                """{"type":"gemini","id":"gemini-resp-shared-01","timestamp":"2026-12-20T10:03:00Z","model":"gemini-2.5-pro","content":"shared","tokens":{"input":14,"cached":4,"output":5,"thoughts":0,"tool":0,"total":19}}""";
            const string userMsg = """{"type":"user","timestamp":"2026-12-20T09:59:59Z","content":"hello"}""";

            // 1) Same batch: two distinct sessions whose first Gemini messages both omit "id" (11 + 23 = 34).
            var tmp = Path.Combine(root, ".gemini", "tmp");
            var chats = Directory.CreateDirectory(Path.Combine(tmp, "proj-a", "chats")).FullName;
            var sessionA = Path.Combine(chats, "session-2026-12-20T10-00-aaaa1111.json");
            var sessionB = Path.Combine(chats, "session-2026-12-20T10-01-bbbb2222.json");
            File.WriteAllText(sessionA, GeminiSnapshotDocument("aaaa1111", "proj-hash", msg11NoId));
            File.WriteAllText(sessionB, GeminiSnapshotDocument("bbbb2222", "proj-hash", msg23NoId));

            var options = new GeminiCliCollectorOptions
            {
                ReadEnvironmentOverrides = false,
                MonotonicMilliseconds = static () => 1_000,
                CheckpointFlushInterval = TimeSpan.Zero
            };
            HarnessCollectContext context;

            await using (var collector = new GeminiCliCollector(options))
            {
                context = new HarnessCollectContext(discovery.NowUtc, store, discovery,
                    await collector.ProbeAsync(discovery));
                var sameBatch = await collector.CollectOnceAsync(context);
                Expect(sameBatch is { EventsRead: 2, EventsInserted: 2, ErrorCode: null },
                    $"Same-batch missing-ID Gemini sessions must both insert: {sameBatch}");

                var aEvent = await store.Inner.GetEventByKeyAsync("gemini_cli:windows:session-2026-12-20T10-00-aaaa1111:0");
                var bEvent = await store.Inner.GetEventByKeyAsync("gemini_cli:windows:session-2026-12-20T10-01-bbbb2222:0");
                Expect(aEvent is { SupersedeState: HarnessSupersedeState.Active, ResponseId: null, TurnId: "0", TotalTokens: 11, Exactness: HarnessExactness.Exact }
                    && bEvent is { SupersedeState: HarnessSupersedeState.Active, ResponseId: null, TurnId: "0", TotalTokens: 23, Exactness: HarnessExactness.Exact },
                    $"Missing-ID Gemini messages must keep ResponseId null and remain active in both sessions: a={aEvent}, b={bEvent}");

                var overview = await store.Inner.GetUsageOverviewAsync();
                Expect(overview.IsExactConserved && overview.ActiveEventCount == 2 && overview.GlobalExactTokens.TotalTokens == 34,
                    $"Expected 11 + 23 = 34 exact tokens across both sessions, got {overview.GlobalExactTokens.TotalTokens} ({overview.ActiveEventCount} active).");

                // Replay via changed header prefix + FullScan must re-read message 0 and stay idempotent at 34.
                File.WriteAllText(sessionA, GeminiSnapshotDocument("aaaa1111", "proj-hash-v2", msg11NoId));
                var replayed = await collector.CollectOnceAsync(context with { NowUtc = context.NowUtc.AddSeconds(5), FullScan = true });
                var afterReplay = await store.Inner.GetUsageOverviewAsync();
                Expect(replayed is { EventsRead: 1, EventsInserted: 0, ErrorCode: null }
                    && afterReplay.IsExactConserved && afterReplay.ActiveEventCount == 2
                    && afterReplay.GlobalExactTokens.TotalTokens == 34,
                    $"Replaying a missing-ID Gemini snapshot changed totals: {replayed}, total={afterReplay.GlobalExactTokens.TotalTokens}");
            }

            // Restart must restore checkpoints with zero replay, accept an appended missing-ID message,
            // and still deduplicate a genuine shared upstream ResponseId across two sessions.
            await using (var restarted = new GeminiCliCollector(options))
            {
                var idle = await restarted.CollectOnceAsync(context with { NowUtc = context.NowUtc.AddSeconds(10) });
                Expect(idle is { EventsRead: 0, EventsInserted: 0, ErrorCode: null },
                    $"Restarted Gemini collector replayed checkpointed missing-ID sessions: {idle}");

                File.WriteAllText(sessionA, GeminiSnapshotDocument("aaaa1111", "proj-hash-v2", msg11NoId, msg5NoId));
                var appended = await restarted.CollectOnceAsync(context with { NowUtc = context.NowUtc.AddSeconds(15), FullScan = true });
                var secondA = await store.Inner.GetEventByKeyAsync("gemini_cli:windows:session-2026-12-20T10-00-aaaa1111:1");
                Expect(appended is { EventsRead: 1, EventsInserted: 1, ErrorCode: null }
                    && secondA is { SupersedeState: HarnessSupersedeState.Active, ResponseId: null, TurnId: "1", TotalTokens: 5 },
                    $"Appending a second missing-ID Gemini message failed after restart: {appended}, event={secondA}");

                var dup1 = Path.Combine(chats, "session-2026-12-20T10-03-dup1.json");
                var dup2 = Path.Combine(chats, "session-2026-12-20T10-03-dup2.json");
                File.WriteAllText(dup1, GeminiSnapshotDocument("dup1", "proj-hash", msgDupRealId));
                File.WriteAllText(dup2, GeminiSnapshotDocument("dup2", "proj-hash", msgDupRealId));
                var deduped = await restarted.CollectOnceAsync(context with { NowUtc = context.NowUtc.AddSeconds(20), FullScan = true });
                var afterDup = await store.Inner.GetUsageOverviewAsync();
                var d1 = await store.Inner.GetEventByKeyAsync("gemini_cli:windows:session-2026-12-20T10-03-dup1:gemini-resp-shared-01");
                var d2 = await store.Inner.GetEventByKeyAsync("gemini_cli:windows:session-2026-12-20T10-03-dup2:gemini-resp-shared-01");
                Expect(deduped is { EventsRead: 2, ErrorCode: null }
                    && afterDup.IsExactConserved && afterDup.ActiveEventCount == 4
                    && afterDup.GlobalExactTokens.TotalTokens == 58
                    && d1 is { ResponseId: "gemini-resp-shared-01", SupersedeState: HarnessSupersedeState.Active }
                    && d2 is { ResponseId: "gemini-resp-shared-01", SupersedeState: HarnessSupersedeState.Duplicate },
                    $"A real shared Gemini response ID must still deduplicate to one active count (+19 => 58): total={afterDup.GlobalExactTokens.TotalTokens}, active={afterDup.ActiveEventCount}");
            }

            // 2) Separate batches in both orders (11 then 23, and 23 then 11) including user preamble & whitespace id.
            foreach (var reverseOrder in new[] { false, true })
            {
                var isolatedRoot = Directory.CreateDirectory(Path.Combine(root, reverseOrder ? "sep-rev" : "sep-fwd")).FullName;
                var isolatedTmp = Path.Combine(isolatedRoot, ".gemini", "tmp");
                var isolatedChats = Directory.CreateDirectory(Path.Combine(isolatedTmp, "proj-b", "chats")).FullName;
                var isolatedStore = new HarnessUsageStore(Path.Combine(isolatedRoot, "tokenscope.db"));
                await isolatedStore.EnsureSchemaAsync();
                var isolatedDiscovery = discovery with { UserProfileDirectory = isolatedRoot };
                var isolatedOptions = new GeminiCliCollectorOptions
                {
                    ReadEnvironmentOverrides = false,
                    MonotonicMilliseconds = static () => 1_000,
                    CheckpointFlushInterval = TimeSpan.Zero
                };

                var firstPath = Path.Combine(isolatedChats, reverseOrder ? "session-second.json" : "session-first.json");
                var secondPath = Path.Combine(isolatedChats, reverseOrder ? "session-first.json" : "session-second.json");
                var firstDoc = GeminiSnapshotDocument(reverseOrder ? "second" : "first", "proj-hash", userMsg, reverseOrder ? msg23BlankId : msg11NoId);
                var secondDoc = GeminiSnapshotDocument(reverseOrder ? "first" : "second", "proj-hash", userMsg, reverseOrder ? msg11NoId : msg23BlankId);
                File.WriteAllText(firstPath, firstDoc);

                await using (var collector = new GeminiCliCollector(isolatedOptions))
                {
                    var probe = await collector.ProbeAsync(isolatedDiscovery);
                    var ctx = new HarnessCollectContext(discovery.NowUtc, isolatedStore, isolatedDiscovery, probe);
                    var r1 = await collector.CollectOnceAsync(ctx);
                    var mid = await isolatedStore.GetUsageOverviewAsync();
                    Expect(r1 is { EventsRead: 1, EventsInserted: 1, ErrorCode: null }
                        && mid.ActiveEventCount == 1
                        && mid.GlobalExactTokens.TotalTokens == (reverseOrder ? 23 : 11),
                        $"First separate-batch Gemini collect failed (reverse={reverseOrder}): {r1}, total={mid.GlobalExactTokens.TotalTokens}");

                    File.WriteAllText(secondPath, secondDoc);
                    var r2 = await collector.CollectOnceAsync(ctx with { NowUtc = ctx.NowUtc.AddSeconds(5), FullScan = true });
                    var both = await isolatedStore.GetUsageOverviewAsync();
                    Expect(r2 is { EventsRead: 1, EventsInserted: 1, ErrorCode: null }
                        && both.IsExactConserved && both.ActiveEventCount == 2 && both.GlobalExactTokens.TotalTokens == 34,
                        $"Second separate-batch Gemini collect failed (reverse={reverseOrder}): {r2}, total={both.GlobalExactTokens.TotalTokens}");
                }

                await using (var restarted = new GeminiCliCollector(isolatedOptions))
                {
                    var probe = await restarted.ProbeAsync(isolatedDiscovery);
                    var ctx = new HarnessCollectContext(discovery.NowUtc.AddSeconds(10), isolatedStore, isolatedDiscovery, probe);
                    var afterRestart = await restarted.CollectOnceAsync(ctx);
                    var finalOverview = await isolatedStore.GetUsageOverviewAsync();
                    Expect(afterRestart is { EventsRead: 0, EventsInserted: 0, ErrorCode: null }
                        && finalOverview.IsExactConserved && finalOverview.ActiveEventCount == 2
                        && finalOverview.GlobalExactTokens.TotalTokens == 34,
                        $"Restart after separate-batch Gemini collect changed totals (reverse={reverseOrder}): total={finalOverview.GlobalExactTokens.TotalTokens}");
                }
            }
        }

        private const string JsonlHeader =
            """{"sessionId":"a0b1c2d3-4444-5555-6666-abcdef123456","projectHash":"proj","startTime":"2026-12-20T10:00:00Z","kind":"main"}""";
        private const string JsonlSession = "a0b1c2d3-4444-5555-6666-abcdef123456";

        private static GeminiCliCollectorOptions JsonlOptions(string root) => new()
        {
            TmpRootOverrides = [root], CheckpointFlushInterval = TimeSpan.Zero, MonotonicMilliseconds = static () => 1_000
        };

        internal static async Task GeminiJsonlLedgerAsync(string root, CountingStore store, HarnessDiscoveryContext discovery)
        {
            var chats = Directory.CreateDirectory(Path.Combine(root, "proj", "chats")).FullName;
            var path = Path.Combine(chats, "session-a0b1c2d3.jsonl");
            WriteChat(Path.Combine(chats, "session-legacy.json"), "legacy");
            var full = GeminiResponse("msg-a");
            File.WriteAllText(Path.ChangeExtension(path, ".json"), Snapshot(
                full.Replace("\"output\":30", "\"output\":20").Replace("\"total\":139", "\"total\":129")));
            var withTools = full[..^1] + ""","toolCalls":[{"id":"tool","result":{"tokens":{"input":999}}}]}""";
            File.WriteAllText(path, JsonlHeader + "\r\n\n" +
                """{"type":"user","id":"user","content":"你好","tokens":{"input":123}}""" + "\n" +
                """{"id":"msg-a","timestamp":"2026-12-20T10:00:00Z","type":"gemini","tokens":null}""" + "\n" +
                """{"$set":{"lastUpdated":"2026-12-20T10:00:02Z"}}""" + "\n" +
                full + "\n" + withTools + "\n" +
                "{\"type\":\"user\",\"content\":\"" + new string('x', 5 * 1024 * 1024) + "\"}\n" +
                GeminiResponse("after-large") + "\n");
            await using var collector = new GeminiCliCollector(JsonlOptions(root));
            var context = new HarnessCollectContext(discovery.NowUtc, store, discovery, await collector.ProbeAsync(discovery));
            var initial = await collector.CollectOnceAsync(context);
            Expect(initial is { EventsRead: 3, EventsInserted: 3, ErrorCode: null } && collector.SkippedMessages == 1
                && store.LastBatch.Select(e => e.ResponseId).SequenceEqual(new[] { "msg-a", "after-large", "legacy" }),
                $"Gemini JSONL discovery, full-message revisions or oversized-line recovery failed: {initial}");
            var first = store.LastBatch[0];
            Expect(first is { SessionId: JsonlSession, TurnId: "msg-a", ResponseId: "msg-a", ModelRaw: "gemini-2.5-pro",
                EventKey: "gemini_cli:windows:session-a0b1c2d3:msg-a", FreshInputTokens: 80, CachedInputTokens: 20,
                OutputTokens: 39, ReasoningOutputTokens: 5, TotalTokens: 139, Exactness: HarnessExactness.Exact },
                "Gemini JSONL ledger mapped the wrong session, response ID or token components.");
            var otlp = new HarnessUsageEvent
            {
                HarnessId = HarnessIds.GeminiCli, BillingProviderId = BillingProviderIds.Google,
                HarnessSourceTier = HarnessSourceTier.VerifiedOtlpGenAi, PlatformEnv = HarnessPlatformEnvs.OtlpLoopback,
                EventKey = "otlp:gemini:msg-a", SessionId = JsonlSession, ResponseId = "msg-a", ModelRaw = "gemini-2.5-pro",
                ObservedAt = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero),
                FreshInputTokens = 80, CachedInputTokens = 20, OutputTokens = 39, ReasoningOutputTokens = 5
            };
            Expect(HarnessFingerprints.ComputePrimaryFingerprint(first) == HarnessFingerprints.ComputePrimaryFingerprint(otlp)
                && CrossHarnessDeduplicator.MatchesLevel3Tuple(first, otlp with { ResponseId = null }),
                "Gemini JSONL must agree with OTLP at L1 and permit session-based L3 fallback.");
            await store.Inner.UpsertUsageEventsAsync([otlp]);
            Expect(await store.Inner.GetEventByKeyAsync(otlp.EventKey) is
                { SupersedeState: HarnessSupersedeState.SupersededByHigherTier, SupersededByKey: "gemini_cli:windows:session-a0b1c2d3:msg-a" },
                "OTLP and native JSONL counted the same response twice.");

            var append = withTools + "\n" + """{"$patch":{"id":"msg-a","content":"ignored"}}""" + "\n" +
                GeminiResponse("new") + "\n";
            File.AppendAllText(path, append);
            Expect(await collector.CollectOnceAsync(context) is { EventsRead: 1, EventsInserted: 1, ErrorCode: null }
                && store.LastBatch.Single().ResponseId == "new"
                && collector.LastJsonlBytesRead == Encoding.UTF8.GetByteCount(append) + 1024,
                "JSONL append should read only the suffix and two pairs of 256-byte identity samples.");
            Expect((await collector.CollectOnceAsync(context)).EventsRead == 0 && collector.LastJsonlBytesRead == 512,
                "Idle Gemini JSONL pass re-read the ledger.");
            var named = Path.Combine(chats, "session-named.JSONL");
            File.WriteAllText(named, GeminiResponse("named") + "\n");
            collector.Name(named);
            Expect((await collector.CollectOnceAsync(context)).EventsRead == 1 && collector.DirectoryScanCount == 1
                && store.LastBatch.Single().SessionId == "session-named", "Named JSONL lookup or stem fallback failed.");
        }

        internal static async Task GeminiSubagentsAsync(string root, CountingStore store, HarnessDiscoveryContext discovery)
        {
            var chats = Directory.CreateDirectory(Path.Combine(root, "proj", "chats")).FullName;
            var parent = Directory.CreateDirectory(Path.Combine(chats, JsonlSession)).FullName;
            var other = Directory.CreateDirectory(Path.Combine(chats, "other-parent")).FullName;
            const string header = """{"sessionId":"abc123","projectHash":"proj","kind":"subagent","directories":[]}""";
            var child = Path.Combine(parent, "abc123.jsonl");
            File.WriteAllText(Path.Combine(chats, "session-a0b1c2d3.jsonl"), JsonlHeader + "\n" +
                """{"id":"main","type":"gemini","timestamp":"2026-12-20T10:00:00Z","tokens":{"input":7}}""" + "\n");
            File.WriteAllText(child, header + "\n" + GeminiResponse("child") + "\n");
            // Legacy snapshots without message IDs reuse ordinal 0 across agents and parents.
            const string legacy = """{"type":"gemini","timestamp":"2026-12-20T10:00:00Z","tokens":{"input":3}}""";
            foreach (var directory in new[] { parent, other })
                File.WriteAllText(Path.Combine(directory, "def456.json"), GeminiSnapshotDocument("def456", "proj", legacy));
            var deep = Path.Combine(Directory.CreateDirectory(Path.Combine(parent, "nested")).FullName, "ignored.jsonl");
            File.WriteAllText(deep, GeminiResponse("ignored") + "\n");

            var now = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);
            var api = new HarnessUsageEvent
            {
                EventKey = "otlp:gemini:child", HarnessId = HarnessIds.GeminiCli, BillingProviderId = BillingProviderIds.Google,
                HarnessSourceTier = HarnessSourceTier.VerifiedOtlpGenAi, PlatformEnv = HarnessPlatformEnvs.OtlpLoopback,
                SessionId = JsonlSession, ObservedAt = now, ModelRaw = "gemini-2.5-pro",
                FreshInputTokens = 80, CachedInputTokens = 20, OutputTokens = 39, ReasoningOutputTokens = 5
            };
            // gemini_cli.api_response has the main session ID and no response ID. It can arrive first.
            await store.Inner.UpsertUsageEventsAsync([api]);
            await using var collector = new GeminiCliCollector(JsonlOptions(root));
            var context = new HarnessCollectContext(now, store, discovery, await collector.ProbeAsync(discovery));
            Expect(await collector.CollectOnceAsync(context) is { EventsRead: 4, EventsInserted: 4, ErrorCode: null },
                "Expected one main chat, one JSONL agent and two legacy agents at exactly one nested level.");
            var first = store.LastBatch.Single(e => e.ResponseId == "child");
            Expect(first is { SessionId: JsonlSession, ParentSessionId: JsonlSession, RootSessionId: JsonlSession }
                && first.EventKey == $"gemini_cli:windows:{JsonlSession}:abc123:child"
                && await store.Inner.GetEventByKeyAsync(api.EventKey) is
                    { SupersedeState: HarnessSupersedeState.SupersededByHigherTier } saved && saved.SupersededByKey == first.EventKey,
                "The subagent did not take ownership of the matching OTLP call by the parent session and L3 tuple.");
            var overview = await store.Inner.GetUsageOverviewAsync();
            Expect(overview.ActiveEventCount == 4 && overview.GlobalExactTokens.TotalTokens == 152
                && await store.Inner.GetEventByKeyAsync($"gemini_cli:windows:{JsonlSession}:def456:0") is
                    { SessionId: JsonlSession, ParentSessionId: JsonlSession, RootSessionId: JsonlSession }
                && await store.Inner.GetEventByKeyAsync("gemini_cli:windows:other-parent:def456:0") is
                    { SessionId: "other-parent", ParentSessionId: "other-parent", RootSessionId: "other-parent" },
                "Short agent IDs or missing message IDs collided, or the OTLP call was counted twice.");

            File.AppendAllText(child, GeminiResponse("next") + "\n" +
                """{"id":"pending","type":"gemini","timestamp":"2026-12-20T10:00:00Z"}""" + "\n");
            collector.Name(deep);
            var coverage = new Tier1CoverageStore(store, collector, now);
            Expect(await collector.CollectOnceAsync(context with { Store = coverage }) is { EventsRead: 1, EventsInserted: 1 }
                && store.LastBatch.Single().ResponseId == "next" && collector.SkippedMessages == 0,
                "A hot append replayed history, read a deeper path or classified a pending message as corrupt.");
            var gate = new HarnessDedupContext
            {
                ActiveTier1LoopbackSessions = coverage.Coverage().Single().Sessions
                    .Select(s => (HarnessIds.GeminiCli, s.SessionId)).ToHashSet()
            };
            var details = api with { EventKey = "otlp:gemini:details", ResponseId = "server-response" };
            Expect(gate.IsTier1ActiveFor(details) && !gate.IsTier1ActiveFor(details with { SessionId = "abc123" }),
                "A pending sibling must leave the parent session covered without claiming the short agent ID.");
            await store.Inner.UpsertUsageEventsAsync([details], gate);
            Expect(await store.Inner.GetEventByKeyAsync(details.EventKey) is { SupersedeState: HarnessSupersedeState.CorroborationOnly },
                "A distinct API response ID bypassed active native coverage.");

            var named = Path.Combine(other, "abc123.jsonl");
            var namedLegacy = Path.Combine(other, "ghi789.json");
            File.WriteAllText(named, header + "\n" + GeminiResponse("named") + "\n");
            File.WriteAllText(namedLegacy, GeminiSnapshotDocument("ghi789", "proj", legacy));
            collector.Name(named);
            collector.Name(namedLegacy);
            File.AppendAllText(child, GeminiResponse("pending") + "\n");
            Expect(await collector.CollectOnceAsync(context) is { EventsRead: 3, EventsInserted: 3, ErrorCode: null }
                && collector.DirectoryScanCount == 1 && store.LastBatch.Any(e => e.ResponseId == "pending")
                && store.LastBatch.Any(e => e.EventKey == "gemini_cli:windows:other-parent:ghi789:0")
                && store.LastBatch.Any(e => e.EventKey == "gemini_cli:windows:other-parent:abc123:named"),
                "Named agent lookup or delayed token collection required a full scan or lost a response.");
            // Move outside the tuple window so only L1 can reconcile this response.
            var identified = api with
            {
                EventKey = "otlp:gemini:named", SessionId = "other-parent", ResponseId = "named", ObservedAt = now.AddMinutes(1)
            };
            await store.Inner.UpsertUsageEventsAsync([identified]);
            Expect(await store.Inner.GetEventByKeyAsync(identified.EventKey) is
                { SupersedeState: HarnessSupersedeState.SupersededByHigherTier, SupersededByKey: "gemini_cli:windows:other-parent:abc123:named" }
                && (await store.Inner.GetUsageOverviewAsync()).GlobalExactTokens.TotalTokens == 152 + 3 * 139 + 3,
                "L2 merged sibling ordinals, or OTLP duplicated a native charge.");
        }

        internal static async Task GeminiSubagentLinksAsync(string root, CountingStore store, HarnessDiscoveryContext discovery)
        {
            var tmp = Path.Combine(root, "tmp");
            var chats = Directory.CreateDirectory(Path.Combine(tmp, "proj", "chats")).FullName;
            var target = Directory.CreateDirectory(Path.Combine(root, "outside")).FullName;
            File.WriteAllText(Path.Combine(target, "abc123.jsonl"), GeminiResponse("linked") + "\n");
            var link = Path.Combine(chats, JsonlSession);
            try { Directory.CreateSymbolicLink(link, target); }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
            {
                Console.WriteLine("SKIP Gemini subagent directory symlink fixture unavailable.");
                return;
            }
            await using var collector = new GeminiCliCollector(JsonlOptions(tmp));
            var context = new HarnessCollectContext(discovery.NowUtc, store, discovery, await collector.ProbeAsync(discovery));
            Expect(await collector.CollectOnceAsync(context) is { EventsRead: 0, ErrorCode: null },
                "Full discovery followed a linked subagent directory.");
            collector.Name(Path.Combine(link, "abc123.jsonl"));
            Expect(await collector.CollectOnceAsync(context) is { EventsRead: 0, ErrorCode: "io_error" }
                && collector.DirectoryScanCount == 1 && store.CheckpointReads == 0,
                "Named discovery crossed a reparse point before opening the agent file.");
        }

        internal static async Task GeminiJsonlUpdatesAsync(string root, CountingStore store, HarnessDiscoveryContext discovery)
        {
            var path = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "proj", "chats")).FullName, "session-live.jsonl");
            const string pending = """{"id":"delayed","timestamp":"2026-12-20T10:00:00Z","type":"gemini","model":"original","tokens":null}""";
            File.WriteAllText(path, JsonlHeader + "\n" + pending + "\n");
            var options = JsonlOptions(root);
            HarnessCollectContext context;
            await using (var collector = new GeminiCliCollector(options))
            {
                context = new(discovery.NowUtc, store, discovery, await collector.ProbeAsync(discovery));
                Expect(await collector.CollectOnceAsync(context) is { EventsRead: 0, ErrorCode: null } && collector.SkippedMessages == 0,
                    "A pending Gemini message must not fabricate zero usage.");
            }

            const string key = "gemini_cli:windows:session-live:delayed";
            const string patch = """{"type":"message_update","messageId":"delayed","tokens":{"input":7,"output":4,"total":11}}""";
            File.AppendAllText(path, patch + "\n");
            await using (var resumed = new GeminiCliCollector(options))
            {
                Expect(await resumed.CollectOnceAsync(context) is { EventsRead: 1, EventsInserted: 1, ErrorCode: null }
                    && store.LastBatch.Single() is { EventKey: key, SessionId: JsonlSession, ModelRaw: "original", TotalTokens: 11 }
                    && store.LastBatch.Single().ObservedAt == new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero),
                    "A delayed usage update lost the message metadata on restart.");
                File.AppendAllText(path, patch + "\n");
                Expect((await resumed.CollectOnceAsync(context)).EventsRead == 0, "An identical token patch was re-emitted.");
                File.AppendAllText(path, GeminiResponse("delayed") + "\n" + GeminiResponse("second") + "\n");
                Expect(await resumed.CollectOnceAsync(context) is { EventsRead: 2, EventsInserted: 1 }
                    && await store.Inner.GetEventByKeyAsync(key) is { TotalTokens: 139, ModelRaw: "gemini-2.5-pro" },
                    "An official full-message revision did not replace the previous exact usage.");
            }

            // A patch for a non-last ID must resolve the original timestamp after eviction.
            await using var restarted = new GeminiCliCollector(options);
            const string corrected = """{"type":"message_update","id":"delayed","updates":{"model":"new-model","tokens":{"input":5,"output":1,"total":6}}}""";
            const string partial = """{"type":"message_update","id":"delayed","tokens":{"input":1,"output":1,"total":9}}""";
            File.AppendAllText(path, patch + "\n" + corrected + "\n" + partial + "\n");
            Expect(await restarted.CollectOnceAsync(context) is { EventsRead: 1, EventsInserted: 0, ErrorCode: null }
                && await store.Inner.GetEventByKeyAsync(key) is { TotalTokens: 6, ModelRaw: "new-model", SessionId: JsonlSession },
                "Several revisions of an older ID must persist the last counters, even when smaller.");
            var overview = await store.Inner.GetUsageOverviewAsync();
            Expect(overview.IsExactConserved && overview.ActiveEventCount == 2 && overview.GlobalExactTokens.TotalTokens == 145
                && (await restarted.CollectOnceAsync(context)).EventsRead == 0, "Updated Gemini messages were counted twice.");
        }

        internal static async Task GeminiJsonlTailAsync(string root, CountingStore store, HarnessDiscoveryContext discovery)
        {
            var path = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "proj", "chats")).FullName, "session-tail.jsonl");
            var prefix = JsonlHeader + "\n" + GeminiResponse("first") + "\r\n";
            var next = GeminiResponse("second");
            File.WriteAllText(path, prefix + next[..40]);
            await using var collector = new GeminiCliCollector(JsonlOptions(root));
            var context = new HarnessCollectContext(discovery.NowUtc, store, discovery, await collector.ProbeAsync(discovery));
            Task<HarnessCollectResult> Collect() => collector.CollectOnceAsync(context);
            Expect(await Collect() is { EventsRead: 1, EventsInserted: 1, ErrorCode: null }
                && collector.IsUnfinished(path), "An incomplete line discarded a complete Gemini response.");
            var saved = await store.Inner.GetCheckpointAsync(HarnessIds.GeminiCli, path);
            Expect(saved is { Completed: false } && saved.ByteOffset == Encoding.UTF8.GetByteCount(prefix)
                && saved.FileLength == new FileInfo(path).Length, "JSONL checkpoint crossed the last newline.");
            File.AppendAllText(path, next[40..]);
            Expect((await Collect()).EventsRead == 0 && collector.IsUnfinished(path), "An unterminated JSON object was committed.");
            File.AppendAllText(path, "\n{broken\n" + GeminiResponse("third") + "\n");
            Expect(await Collect() is { EventsRead: 2, EventsInserted: 2, ErrorCode: null } && !collector.IsUnfinished(path)
                && store.LastBatch.Select(e => e.ResponseId).SequenceEqual(new[] { "second", "third" }),
                "Tail recovery replayed history or swallowed a subsequent valid line.");

            File.AppendAllText(path, "{\"type\":\n");
            Expect((await Collect()).EventsRead == 0 && collector.IsUnfinished(path),
                "A malformed final line advanced the checkpoint.");
            var stamp = File.GetLastWriteTimeUtc(path);
            var replacement = File.ReadAllText(path).Replace("first", "other", StringComparison.Ordinal)
                + GeminiResponse("fourth") + "\n";
            File.WriteAllText(path, replacement);
            File.SetLastWriteTimeUtc(path, stamp);
            Expect(await Collect() is { EventsRead: 4, EventsInserted: 2, ErrorCode: null }
                && store.LastBatch[0].ResponseId == "other", "A growing rewrite with the same mtime bypassed prefix verification.");
            File.WriteAllText(path, GeminiResponse("short") + "\n");
            Expect(await Collect() is { EventsRead: 1, EventsInserted: 1 } && store.LastBatch.Single().SessionId == "session-tail",
                "Truncation reused the previous session or skipped the new first record.");
        }

        internal static async Task SourceFileTieringSevenContractsAsync(string root, CountingStore store, HarnessDiscoveryContext discovery)
        {
            var tmp = Path.Combine(root, "tmp");
            var chats = Directory.CreateDirectory(Path.Combine(tmp, "proj", "chats")).FullName;
            string Chat(string id) => Path.Combine(chats, $"session-{id}.json");
            var a = Chat("a");
            var b = Chat("b");
            var cold = Chat("cold");
            var old = discovery.NowUtc.AddHours(-1).UtcDateTime;
            WriteChat(a, "a1");
            WriteChat(cold, "c1");
            File.SetLastWriteTimeUtc(cold, old);
            long clock = 1_000;
            var options = new GeminiCliCollectorOptions { TmpRootOverrides = [tmp] };
            var collector = new GeminiCliCollector(options) { MonotonicMilliseconds = () => clock };
            var context = new HarnessCollectContext(discovery.NowUtc, store, discovery, await collector.ProbeAsync(discovery));
            Task<HarnessCollectResult> Collect() => collector.CollectOnceAsync(context);
            try
            {
                Expect((await Collect()).EventsRead == 2 && collector.DirectoryScanCount == 1, "First round must be full.");
                WriteChat(b, "b1");
                WriteChat(a, "a1", "a2");
                clock = 30_999;
                Expect((await Collect()).EventsRead == 1 && store.LastBatch.Single().ResponseId == "a2" &&
                    collector.DirectoryScanCount == 1, "Hot pass enumerated files or missed a hot append.");
                var aRows = await store.Inner.GetEventsBySessionAsync(HarnessIds.GeminiCli, "session-a");
                Expect(aRows.Sum(e => e.TotalTokens) == 278, "Hot append disagreed with the complete session.");
                clock = 31_000;
                Expect((await Collect()).EventsRead == 1 && store.LastBatch.Single().ResponseId == "b1" &&
                    collector.DirectoryScanCount == 2, "Full scan was not due at 30 seconds.");

                // MarkRead kept the initially read cold file hot until this second full pass.
                WriteChat(cold, "c1", "c2");
                File.SetLastWriteTimeUtc(cold, old);
                Expect((await Collect()).EventsRead == 0 && collector.DirectoryScanCount == 2, "Cold file read in a hot pass.");
                clock = 61_000;
                Expect((await Collect()).EventsRead == 1 && store.LastBatch.Single().ResponseId == "c2",
                    "Cold append missed at the next full scan.");
                WriteChat(cold, "c1", "c2", "c3");
                File.SetLastWriteTimeUtc(cold, old);
                Expect((await Collect()).EventsRead == 1 && collector.DirectoryScanCount == 3, "MarkRead did not retain a cold file.");
                clock = 91_000;
                await Collect();
                clock = 121_000;
                await Collect();

                WriteChat(cold, "c1", "c2", "c3", "c4");
                File.SetLastWriteTimeUtc(cold, old);
                collector.Name(Path.Combine(chats, "SESSION-COLD.JSON"));
                var named = Chat("named");
                WriteChat(named, "named-1");
                collector.Name(named);
                var scans = collector.DirectoryScanCount;
                Expect((await Collect()).EventsRead == 2 && collector.DirectoryScanCount == scans,
                    "Listed spelling or unlisted point lookup forced directory enumeration.");
                WriteChat(named, "named-1", "named-2");
                Expect((await Collect()).EventsRead == 0, "Named paths must be drained exactly once.");

                var cached = collector.CachedSessionCount;
                File.Delete(a);
                Expect((await Collect()).ErrorCode == "io_error" && collector.CachedSessionCount == cached,
                    "Missing hot file was forgotten before a successful full listing.");
                Expect((await Collect()).EventsRead == 1 && collector.DirectoryScanCount == ++scans &&
                    collector.CachedSessionCount == cached - 1, "Missing hot file did not trigger a full retry.");
                File.WriteAllText(b, "{\"messages\":[");
                Expect((await Collect()).ErrorCode == "invalid_json", "Broken hot JSON was accepted.");
                WriteChat(b, "b1", "b2");
                Expect((await Collect()).EventsRead == 1 && collector.DirectoryScanCount == ++scans,
                    "Hot read failure lost the last good snapshot or did not force a full scan.");

                var parked = Path.Combine(root, "parked");
                Directory.Move(tmp, parked);
                try
                {
                    cached = collector.CachedSessionCount;
                    var failed = await collector.CollectOnceAsync(context with { FullScan = true });
                    Expect(failed.ErrorCode == "io_error" && collector.CachedSessionCount == cached,
                        "A failed enumeration replaced the last good listing.");
                }
                finally { Directory.Move(parked, tmp); }
                scans = collector.DirectoryScanCount;
                await Collect();
                Expect(collector.DirectoryScanCount == ++scans, "Enumeration failure did not force a full retry.");

                clock = 1_000;
                await Collect();
                clock = 500;
                WriteChat(Chat("rollback"), "rollback-1");
                Expect((await Collect()).EventsRead == 1 && collector.DirectoryScanCount == scans + 2, "Clock rollback skipped a full scan.");
                options.ColdFileTiering = false;
                scans = collector.DirectoryScanCount;
                await Collect();
                for (var i = 0; i < 65; i++) WriteChat(Chat($"many-{i}"), $"many-{i}");
                Expect((await Collect()).EventsRead == 65 && collector.DirectoryScanCount == scans + 2 &&
                    collector.CachedSessionCount == 64, "Disabled tiering must always enumerate and keep the parsed LRU bounded.");
                Expect((await Collect()).EventsRead == 0, "LRU eviction replayed unchanged sessions.");
            }
            finally
            {
                var watch = Stopwatch.StartNew();
                await collector.DisposeAsync();
                Expect(watch.Elapsed < TimeSpan.FromSeconds(2), "Gemini shutdown exceeded the bounded checkpoint budget.");
            }
        }

        internal sealed class CountingStore(HarnessUsageStore store) : IHarnessUsageStore
        {
            internal HarnessUsageStore Inner { get; } = store;
            internal int EventWrites { get; private set; }
            internal int CheckpointReads { get; private set; }
            internal int CheckpointWrites { get; private set; }
            internal IReadOnlyList<HarnessUsageEvent> LastBatch { get; private set; } = [];

            public Task<HarnessUsageWriteResult> UpsertUsageEventsAsync(IReadOnlyList<HarnessUsageEvent> events,
                CancellationToken cancellationToken = default) => UpsertUsageEventsAsync(events, null, cancellationToken);

            public Task<HarnessUsageWriteResult> UpsertUsageEventsAsync(IReadOnlyList<HarnessUsageEvent> events,
                HarnessDedupContext? dedupContext, CancellationToken cancellationToken = default)
            {
                EventWrites++;
                LastBatch = events;
                return Inner.UpsertUsageEventsAsync(events, dedupContext, cancellationToken);
            }

            public Task<HarnessCheckpoint?> GetCheckpointAsync(string harnessId, string sourcePath, CancellationToken cancellationToken = default)
            {
                CheckpointReads++;
                return Inner.GetCheckpointAsync(harnessId, sourcePath, cancellationToken);
            }

            public Task UpsertCheckpointAsync(HarnessCheckpoint checkpoint, CancellationToken cancellationToken = default)
                => UpsertCheckpointsAsync([checkpoint], cancellationToken);

            public Task UpsertCheckpointsAsync(IReadOnlyList<HarnessCheckpoint> checkpoints, CancellationToken cancellationToken = default)
            {
                CheckpointWrites++;
                return Inner.UpsertCheckpointsAsync(checkpoints, cancellationToken);
            }

            public Task EnsureSchemaAsync(CancellationToken cancellationToken = default) => Inner.EnsureSchemaAsync(cancellationToken);
            public Task UpsertRegistryEntryAsync(HarnessRegistryEntry entry, CancellationToken cancellationToken = default)
                => Inner.UpsertRegistryEntryAsync(entry, cancellationToken);
            public Task UpsertRegistryEntriesAsync(IReadOnlyList<HarnessRegistryEntry> entries, CancellationToken cancellationToken = default)
                => Inner.UpsertRegistryEntriesAsync(entries, cancellationToken);
            public Task<IReadOnlyList<HarnessRegistryEntry>> GetRegistryEntriesAsync(bool includeNotInstalled = false,
                CancellationToken cancellationToken = default) => Inner.GetRegistryEntriesAsync(includeNotInstalled, cancellationToken);
            public Task<int> ReconcileHigherTierEventsAsync(IReadOnlyList<HarnessUsageEvent> higherTierEvents,
                CancellationToken cancellationToken = default) => Inner.ReconcileHigherTierEventsAsync(higherTierEvents, cancellationToken);
            public Task<HarnessUsageOverviewSnapshot> GetUsageOverviewAsync(DateTimeOffset? fromUtc = null, DateTimeOffset? toUtc = null,
                CancellationToken cancellationToken = default) => Inner.GetUsageOverviewAsync(fromUtc, toUtc, cancellationToken);
            public Task<IReadOnlyList<HarnessUsageBreakdownRow>> GetUsageByHarnessAsync(DateTimeOffset? fromUtc = null,
                DateTimeOffset? toUtc = null, CancellationToken cancellationToken = default) =>
                Inner.GetUsageByHarnessAsync(fromUtc, toUtc, cancellationToken);
            public Task<IReadOnlyList<BillingProviderUsageBreakdownRow>> GetUsageByBillingProviderAsync(DateTimeOffset? fromUtc = null,
                DateTimeOffset? toUtc = null, CancellationToken cancellationToken = default) =>
                Inner.GetUsageByBillingProviderAsync(fromUtc, toUtc, cancellationToken);
        }
    }
}
