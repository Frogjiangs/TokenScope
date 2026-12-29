using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.ClaudeCode;
using TokenScope.Core.ClaudeCode.Forecast;
using TokenScope.Core.Forecast.Adapters;

internal static class ClaudeCostStateSnapshotSpecs
{
    private const string Session = "synthetic-session";
    private const string Account = "11111111-1111-4111-8111-111111111111";
    private const string Org = "22222222-2222-4222-8222-222222222222";

    public static async Task RunAllAsync()
    {
        await UpgradeAndCheckpointAsync();
        await RestartAndReconcileAsync();
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static async Task UpgradeAndCheckpointAsync()
    {
        await using var f = await Fixture.CreateAsync();
        await using var collector = f.Collector();
        await File.WriteAllLinesAsync(f.Transcript, [
            """{"type":"cost-state","totalCostUSD":7}""",
            f.Message(10, "legacy", 250_000),
            """{"type":"cost-state","modelUsage":{"old":1}}"""
        ]);
        await collector.ScanAsync();
        Require(await f.ScalarAsync("SELECT COUNT(*) FROM cc_cost_state_snapshots") is 0L
            && (await f.Store.GetSessionsAsync())[Session].ReportedCostUsd == 7m,
            "A missing clock or missing total manufactured a snapshot or erased the last session total.");
        // A chunk with no cost-state has no dependency on the new table.
        await f.RunAsync("DROP TABLE cc_cost_state_snapshots;");
        await File.AppendAllLinesAsync(f.Transcript, ["""{"type":"custom-title","customTitle":"legacy"}"""]);
        await collector.ScanAsync();
        var offset = (await f.Store.GetFileStatesAsync())[f.Transcript].Offset;
        await f.ResolveAsync();
        Require((await f.ReadAsync()).CostSessions.Count == 0
            && await f.ScalarAsync("SELECT COUNT(*) FROM sqlite_master WHERE name='cc_cost_state_snapshots'") is 0L,
            "Reading a legacy ledger created a table or invented an opening balance.");
        var upgraded = new ClaudeCodeStore(f.Store.DatabasePath);
        await upgraded.InitializeAsync();
        await upgraded.InitializeAsync();
        Require(await f.ScalarAsync("SELECT value FROM cc_meta WHERE key='schema_version'") is "1"
            && await f.ScalarAsync("SELECT value FROM cc_meta WHERE key='quota_signals.schema_version'") is "2"
            && await f.ScalarAsync("SELECT COUNT(*) FROM cc_cost_state_snapshots") is 0L
            && (await upgraded.GetFileStatesAsync())[f.Transcript].Offset == offset
            && (await upgraded.GetTotalsAsync()).Messages == 1
            && (await upgraded.GetSessionsAsync())[Session] is { Title: "legacy", ReportedCostUsd: 7m },
            "An additive upgrade reset a cursor, backfilled a balance or altered the legacy ledger.");

        await File.AppendAllLinesAsync(f.Transcript, [f.Cost(20, 7m), f.Message(25, "next", 1_000_000), f.Cost(30, 11m)]);
        await f.RunAsync("""
            CREATE TRIGGER stop_snapshot BEFORE INSERT ON cc_cost_state_snapshots WHEN NEW.total_cost_usd=11
            BEGIN SELECT RAISE(ABORT, 'stop snapshot'); END;
            """);
        try
        {
            await collector.ScanAsync();
            throw new InvalidOperationException("The simulated snapshot failure did not fire.");
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 19 && ex.Message.Contains("stop snapshot", StringComparison.Ordinal))
        {
            Require((await upgraded.GetFileStatesAsync())[f.Transcript].Offset == offset
                && (await upgraded.GetTotalsAsync()).Messages == 1
                && await f.ScalarAsync("SELECT COUNT(*) FROM cc_cost_state_snapshots") is 0L,
                "The cursor, message and first snapshot did not roll back together.");
        }
        await f.RunAsync("DROP TRIGGER stop_snapshot;");
        await collector.ScanAsync();
        Require((await f.ReadAsync()).CostSessions.Single().Snapshots.Select(x => x.TotalUsd).SequenceEqual([7m, 11m])
            && (await upgraded.GetTotalsAsync()).Messages == 2
            && await f.ScalarAsync("SELECT reported_model_usage FROM cc_sessions") is """{"old":1}""",
            "Retry lost the real opening snapshot, duplicated a message or cleared model usage.");
    }

    private static async Task RestartAndReconcileAsync()
    {
        await using var f = await Fixture.CreateAsync();
        var calls = Directory.CreateDirectory(Path.Combine(f.Project, Session, "subagents", "model-calls"));
        await File.WriteAllLinesAsync(Path.Combine(calls.FullName, "attempts.jsonl.record"),
            [f.Side(20, "WebSearch"), f.Side(40, "compact"), f.Side(60, "WebSearch")]);
        await File.WriteAllLinesAsync(f.Transcript, [
            JsonSerializer.Serialize(new { type = "session-owner", accountUuid = Account, organizationUuid = Org }),
            f.Cost(0, 0m), f.Message(10, "first", 1_000_000, searches: 2),
            JsonSerializer.Serialize(new { type = "user", timestamp = f.At(30), toolUseResult = new { ok = true } })
        ]);
        await using (var initial = f.Collector())
        {
            await initial.ScanAsync();
            await f.ResolveAsync();
            var first = await f.ReadAsync();
            var opening = first.CostSessions.Single().Snapshots.Single();
            Require(opening.At == f.At(0) && opening.TotalUsd == 0m && opening.RecordedAt > f.At(70)
                && (await f.ReadAsync(f.At(70))).CostSessions.Count == 0
                && Settle(first).Count(s => s.Gap.HasValue) == 3,
                "An opening zero was lost, visible before arrival or enough on its own to bill a side call.");
        }

        // The tool result had no ledger row. Its timestamp is across a process
        // boundary, immediately before this undated closing counter.
        await File.AppendAllLinesAsync(f.Transcript, [
            """{"type":"cost-state","totalCostUSD":4.32}""", f.Cost(31, 4.32m),
            f.Cost(50, 0m), f.Message(55, "second", 250_000), f.Cost(70, 1.25m)
        ]);
        await using var resumed = f.Collector();
        await resumed.ScanAsync();
        var evidence = await f.ReadAsync();
        var session = evidence.CostSessions.Single();
        Require(session.SessionKey == ClaudeQuotaSignalKeys.ShortHash(Session)
            && session.Snapshots.Select(s => (s.At, s.TotalUsd)).SequenceEqual(
                [(f.At(0), 0m), (f.At(30), 4.32m), (f.At(50), 0m), (f.At(70), 1.25m)])
            && session.Ledger.Sum(x => x.Usd) == 5.02m
            && (await f.Store.GetSessionsAsync())[Session].ReportedCostUsd == 1.25m,
            "The file clock, reset, main search fee or session total did not survive incremental ingestion.");
        var settled = Settle(evidence);
        Require(settled.Count == 3 && settled.All(s => s.Account == ClaudeQuotaSignalKeys.Hash(Account))
            && settled[0].Charge is { TotalTokens: 0, SideChargeUsd: 0.30m } firstCharge
            && firstCharge.At == f.At(20) && firstCharge.AvailableAt >= session.Snapshots[1].RecordedAt
            && settled[1].Charge is null && settled[1].Gap?.From == f.At(40)
            && settled[2].Charge is { TotalTokens: 0, SideChargeUsd: 0.25m } lastCharge && lastCharge.At == f.At(60),
            "The reconciler missed a bracket, double-billed a main cost or crossed a counter reset.");

        await File.AppendAllLinesAsync(f.Transcript, [f.Cost(71, 1.25m)]);
        await resumed.ScanAsync();
        var replay = await resumed.RescanAllAsync();
        var again = await f.ReadAsync();
        Require(replay.NewMessages == 0 && replay.AddedTokens == 0
            && again.CostSessions.Single().Snapshots.SequenceEqual(session.Snapshots)
            && Settle(again).SequenceEqual(settled) && (await f.Store.GetTotalsAsync()).Messages == 2,
            "A repeated total or full replay changed a receipt, side charge or precise usage row.");

        // The previous value in time at 65 was zero, but the value in the file
        // just fell from 1.25. The zero at 90 is still a repeat on the next scan.
        await File.AppendAllLinesAsync(f.Transcript, [f.Cost(65, 0m), f.Cost(90, 0m), f.Cost(80, 0.1m)]);
        await resumed.ScanAsync();
        var stale = await f.ReadAsync();
        var states = stale.CostSessions.Single().Snapshots;
        await resumed.RescanAllAsync();
        Require(states.Count == 6 && states[^2].At == f.At(65) && states[^1].At == f.At(80)
            && Settle(stale).Count(s => s.Gap.HasValue) == 3
            && (await f.ReadAsync()).CostSessions.Single().Snapshots.SequenceEqual(states),
            "A stale reset was hidden, sorted into a valid bracket or duplicated on replay.");
    }

    private static IReadOnlyList<ClaudeSettlement> Settle(ClaudeQuotaEvidence evidence) =>
        ClaudeSideChargeReconciler.Settle(new ClaudeSnapshot(evidence.Input, default), evidence, default);

    private sealed class Fixture : ClaudeLedgerWorld
    {
        private readonly ClaudeQuotaSignalStore _signals;
        private string Projects => Path.Combine(Folder, "projects");
        public string Project => Path.Combine(Projects, "fixture");
        public string Transcript => Path.Combine(Project, Session + ".jsonl");

        private Fixture() : base(0, DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 3600))
        {
            _signals = new(Store.DatabasePath);
        }

        public static async Task<Fixture> CreateAsync()
        {
            var f = new Fixture();
            Directory.CreateDirectory(f.Project);
            await File.WriteAllTextAsync(Path.Combine(f.Folder, ".claude.json"), JsonSerializer.Serialize(new
            {
                firstStartTime = f.At(-120), oauthAccount = new { accountUuid = Account, organizationUuid = Org }
            }));
            await f.Store.InitializeAsync();
            await f._signals.InitializeAsync();
            await f.OpenAsync();
            return f;
        }

        public ClaudeCodeCollector Collector() => new(Store, new ClaudeCodeCollectorOptions
        {
            Discover = () => new ClaudeRootDiscovery(
                [new("t3:fixture", Folder, Projects, [new(ClaudeRootKinds.T3Instance, "fixture", true)])], [], [], Now)
        });

        public async Task ResolveAsync()
        {
            var identities = new ClaudeQuotaIdentities();
            var link = new ClaudeQuotaLink("fixture", identities.Account(Account)!, identities.Organization(Org)!,
                At(-120), "claude_json_snapshot");
            await _signals.ResolveAsync(identities, [link], [], [], DateTimeOffset.UtcNow, default);
        }

        public Task<ClaudeQuotaEvidence> ReadAsync(DateTimeOffset? at = null) =>
            _signals.ReadUnifiedQuotaAsync(at ?? DateTimeOffset.UtcNow, true, default);

        public DateTimeOffset At(int second) => Now.AddSeconds(second);

        public string Cost(int second, decimal usd) =>
            JsonSerializer.Serialize(new { type = "cost-state", timestamp = At(second), totalCostUSD = usd });

        public string Message(int second, string id, int input, int searches = 0) => JsonSerializer.Serialize(new
        {
            type = "assistant", timestamp = At(second),
            message = new { id, model = ClaudeModelPricing.CurrentOpus,
                usage = new { input_tokens = input, server_tool_use = new { web_search_requests = searches } } }
        });

        public string Side(int second, string source) => JsonSerializer.Serialize(new
        {
            type = "attachment", sessionId = Session, timestamp = At(second),
            attachment = new { type = "model_call", source, sent = new { model = ClaudeModelPricing.CurrentOpus } }
        });
    }
}
