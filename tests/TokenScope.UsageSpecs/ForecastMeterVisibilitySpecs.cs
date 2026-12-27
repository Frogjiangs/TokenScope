using Microsoft.Data.Sqlite;
using TokenScope.Core.Domain;
using TokenScope.Core.Ingestion;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;

internal static class ForecastMeterVisibilitySpecs
{
    private static readonly DateTimeOffset Start = DateTimeOffset.FromUnixTimeSeconds(
        DateTimeOffset.UtcNow.AddDays(-3).ToUnixTimeSeconds());
    private static readonly DateTimeOffset Import = Start.AddDays(4);
    private static readonly DateTimeOffset Reset = Start.AddDays(7);
    private const string A = "aa11111111", B = "bb22222222";
    private static DateTimeOffset T(int minute) => Start.AddMinutes(minute);

    public static async Task RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("tokenscope-meter-visibility-");
        try
        {
            var db = new TelemetryRepository(Path.Combine(root.FullName, "slots.db"));
            await db.InitializeAsync(runAccountingQualityDiagnostic: false);
            await IndependentSlotsAsync(db);
            var clocks = new TelemetryRepository(Path.Combine(root.FullName, "clocks.db"));
            await clocks.InitializeAsync(runAccountingQualityDiagnostic: false);
            await EvidenceClocksAsync(clocks, root.FullName);
            var aliases = new TelemetryRepository(Path.Combine(root.FullName, "aliases.db"));
            await aliases.InitializeAsync(runAccountingQualityDiagnostic: false);
            await CrossShardAliasesAsync(aliases);
            await ExactMeterTextAsync(Path.Combine(root.FullName, "text.db"));
            await ResponseRangeAsync(Path.Combine(root.FullName, "wide.db"));
            await OwnModelOverDeferredContextAsync(Path.Combine(root.FullName, "context.db"));
            await DirectAndPageKeysAsync(Path.Combine(root.FullName, "evidence-keys.db"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }

    private static async Task ResponseRangeAsync(string path)
    {
        var db = new TelemetryRepository(path);
        await db.InitializeAsync(runAccountingQualityDiagnostic: false);
        var at = T(1).AddTicks(17);
        await using (var cx = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            await cx.OpenAsync();
            using var cmd = cx.CreateCommand();
            cmd.CommandText = """
                WITH RECURSIVE ids(i) AS (VALUES(1) UNION ALL SELECT i+1 FROM ids WHERE i<8193),
                variants(i,fp,total,arrival) AS (
                    SELECT i,'b',i,$at FROM ids
                    UNION ALL SELECT 4097,'a',9000,$later
                    UNION ALL SELECT 8193,'z',10000,$at
                )
                INSERT INTO codex_response_ledger
                  (issuer,response_id,content_fingerprint,ledger_epoch,session_id,turn_id,observed_at,
                   source_path,source_ordinal,source_line_offset,input_tokens,cached_input_tokens,
                   cache_write_input_tokens,output_tokens,reasoning_output_tokens,total_tokens,
                   session_kind,inserted_at,record_model)
                SELECT 'issuer','r'||i,fp,$epoch,'s','t',$at,'file',i,i,total,0,
                       0,0,0,total,'main',arrival,'gpt-6.3-astra' FROM variants;
                """;
            cmd.Parameters.AddWithValue("$epoch", TelemetryRepository.CodexResponseLedgerEpoch);
            cmd.Parameters.AddWithValue("$at", at.UtcDateTime.ToString("O"));
            cmd.Parameters.AddWithValue("$later", T(3).UtcDateTime.ToString("O"));
            await cmd.ExecuteNonQueryAsync();
        }
        var prior = await db.ReadQuotaForecastAsync(T(2), default, live:true);
        var after = await db.ReadQuotaForecastAsync(T(4), default, live:true);
        Check(prior.Calls.Count == 8193 && after.Calls.Count == 8193 &&
              prior.Calls.All(c => c.At == at) && after.Calls.All(c => c.At == at) &&
              prior.Calls.Sum(c => c.Tokens) == 8193L * 8194 / 2 &&
              after.Calls.Sum(c => c.Tokens) == prior.Calls.Sum(c => c.Tokens) + 9000 - 4097,
              "A meter chunk lost a response or used a later conflicting variant too early.");
    }

    private static async Task OwnModelOverDeferredContextAsync(string path)
    {
        var db = new TelemetryRepository(path);
        await db.InitializeAsync(runAccountingQualityDiagnostic: false);
        var session = Guid.NewGuid().ToString();
        var tracker = new CodexResponseLedgerTracker(
            Path.Combine(Path.GetDirectoryName(path)!, $"rollout-{session}.jsonl"));
        var batch = new CodexResponseLedgerBatch();
        CodexResponseLedgerEntry Call(char key, long tokens, string? record, string? inline, string settings) =>
            new("codex", new string(key, 64), "own-" + key, session, null, "turn-" + key, null,
                T(1), tracker.SourcePath, key, 1, new TokenUsage(tokens, 0, 0, 0, 0, tokens),
                record, inline, new(settings, "priority", T(0), 0), "root", null, null, null);
        batch.Responses.Add(Call('A', 101, "own-record", null, "own-record"));
        batch.Responses.Add(Call('B', 102, null, "own-tc", "own-tc"));
        batch.Responses.Add(Call('C', 103, "own-record", null, "ctx-other"));
        batch.TurnContexts.Add(new("turn-A", session, "ctx-other", null, T(7), tracker.SourcePath, 2));
        batch.TurnContexts.Add(new("turn-B", session, "ctx-other", null, T(7), tracker.SourcePath, 2));
        batch.TurnContexts.Add(new("turn-C", session, "ctx-other", null, T(7), tracker.SourcePath, 2));
        await db.ApplyCodexResponseLedgerBatchAsync(tracker, batch, 0, Start.UtcDateTime, false);
        var prior = await db.ReadQuotaForecastAsync(T(4), default);
        var after = await db.ReadQuotaForecastAsync(T(8), default);
        foreach (var (label, forecast) in new[] { ("before", prior), ("after", after) })
        {
            Check(forecast.Calls.Count == 3 && forecast.Calls.All(c => c.At == T(1) && c.AvailableAt == T(1))
                && forecast.Calls.Single(c => c.Tokens == 101) is { Model: "own-record", Tier: "fast" }
                && forecast.Calls.Single(c => c.Tokens == 102) is { Model: "own-tc", Tier: "fast" }
                && forecast.Calls.Single(c => c.Tokens == 103) is { Model: "own-record", Tier: "unknown" },
                $"{label}: deferred turn context replaced own model, tier match or arrival time.");
        }
        Console.WriteLine("PASS own model: record/turn_context beats a different deferred context before and after T+7.");
    }

    private static async Task ExactMeterTextAsync(string path)
    {
        var db = new TelemetryRepository(path);
        await db.InitializeAsync(runAccountingQualityDiagnostic: false);
        var time = T(1).AddTicks(1234567);
        string[] sessions = ["A-会话", "a-会话", "é", "e\u0301"];
        for (var i = 0; i < sessions.Length; i++)
            await db.InsertQuotaSampleAsync("stamp-" + i, "codex", sessions[i], time,
                new QuotaWindow("primary", 20, 300, Reset, "pro", ProvenanceGrade.OfficialLive));

        // Historical offset text takes the provider's parser, while new
        // ledger timestamps retain all seven digits through the fast path.
        var withOffset = T(2).AddTicks(7).ToOffset(TimeSpan.FromHours(2));
        await using (var cx = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            await cx.OpenAsync();
            using var command = cx.CreateCommand();
            command.CommandText = """
                INSERT INTO quota_samples (event_key,provider,session_id,observed_at,window_name,used_percent,
                    window_minutes,resets_at,plan_type,provenance,source,quality_epoch)
                VALUES ('offset','codex','offset',$at,'primary',21,300,$reset,'pro','OfficialLive',$source,$epoch)
                """;
            command.Parameters.AddWithValue("$at", withOffset.ToString("O"));
            command.Parameters.AddWithValue("$reset", Reset.UtcDateTime.ToString("O"));
            command.Parameters.AddWithValue("$source", QuotaSources.CodexLocalJsonl);
            command.Parameters.AddWithValue("$epoch", TelemetryRepository.CurrentQualityEpoch);
            await command.ExecuteNonQueryAsync();
        }
        var rows = (await db.ReadQuotaForecastAsync(T(200), default, live: true)).Readings;
        Check(rows.Count == 5 && sessions.All(id => rows.Single(r => r.Session == id).At.EqualsExact(time))
            && rows.Single(r => r.Session == "offset").At.EqualsExact(withOffset),
            "The meter reader changed session spelling, fractional precision or historical offsets.");
    }

    private static CodexRateLimitObservation Observation(char key, int at, int used, string? session = null) => new()
    {
        SourceEventKey = new string(key, 32), EquivalenceKey = new string(key, 32),
        Source = session is null ? CodexRateLimitObservationSources.CodexAppServer : CodexRateLimitObservationSources.CodexJsonl,
        ThreadId = session, OriginThreadId = session, EventOrdinal = 7,
        ObservedAt = T(at), ObservedAtRaw = T(at).UtcDateTime.ToString("O"), IngestedAt = Import,
        FetchedAt = T(at), PlanType = "pro", LimitId = "codex",
        PrimaryUsedPercent = used, PrimaryWindowMinutes = 300, PrimaryResetsAtUnix = Reset.ToUnixTimeSeconds()
    };

    private static CodexRateLimitAccountLink Link(CodexRateLimitObservation row, string key, int at, int stored) =>
        CodexRateLimitObservationExtractor.CreateAccountLink("observation", row.SourceEventKey, null, key,
            CodexRateLimitAccountEvidence.AppServerAccountHash, null, T(at), Import.AddMinutes(stored));

    private static async Task DirectAndPageKeysAsync(string path)
    {
        var db = new TelemetryRepository(path);
        await db.InitializeAsync(runAccountingQualityDiagnostic: false);
        var upper = Observation('A', 1, 10);
        var lower = Observation('a', 2, 20);
        var page = Observation('B', 3, 30, "page-session") with { PageId = "p2" };
        var missing = Observation('C', 4, 40);
        await db.InsertCodexRateLimitObservationsAsync([upper, lower, page, missing]);
        var pageLink = CodexRateLimitObservationExtractor.CreateAccountLink("thread_page", "page-session|p2", 7,
            B, CodexRateLimitAccountEvidence.RolloutCreatorAccountHash, null, T(0), Import);
        await db.InsertCodexRateLimitAccountLinksAsync([Link(upper,A,0,0), Link(lower,B,0,0), pageLink]);
        var rows = (await db.ReadQuotaForecastAsync(T(6), default)).Readings;
        Check(rows.Count == 4 && rows.Single(r => r.Used == 10).Account == A
            && rows.Single(r => r.Used == 20).Account == B && rows.Single(r => r.Used == 30).Account == B
            && rows.Single(r => r.Used == 40).Account is null, "Event key case, page evidence or anonymity changed.");
        await db.InsertCodexRateLimitAccountLinksAsync([Link(page,A,5,5)]);
        var conflict = await db.ReadQuotaForecastAsync(T(6), default);
        Check(!conflict.Readings.Any(r => r.Used == 30) && conflict.Gaps.Contains(T(3)),
            "Direct evidence contradicting page evidence must not be skipped.");
    }

    private static async Task IndependentSlotsAsync(TelemetryRepository db)
    {
        QuotaSampleWrite Sample(string window, int length, int at, double used, DateTimeOffset? reset) =>
            new($"s-{at}", "codex", null, T(at), new QuotaWindow(window, used, length, reset, "pro", ProvenanceGrade.OfficialLive)
                { Source = QuotaSources.CodexAppServerV2, FetchedAt = T(at) });
        async Task Save(QuotaSampleWrite row) =>
            await db.InsertQuotaSampleAsync(row.EventKey, "codex", null, row.Timestamp, row.Quota);
        await Save(Sample("primary", 300, 1, 30, Reset));
        await Save(Sample("secondary", 10080, 2, 11, Reset));
        await Save(Sample("primary", 300, 4, 31, null));
        var q1 = await db.ReadQuotaForecastAsync(T(5), default);
        Check(q1.Readings.Count == 2 && q1.Readings.Single(r => r.Window == "secondary").Used == 11
            && q1.UnanchoredReadings?.Single() is { Window: "primary", Minutes: 300, Used: 31 }
            && q1.Unanchored == q1.UnanchoredReadings[0], "A short missing reset damaged the long reading.");

        await Save(Sample("primary", 300, 6, 32, null));
        await Save(Sample("secondary", 10080, 7, 13, null));
        var legacy = new QuotaAccountScopeV12(new string('a', 64), TelemetryRepository.AccountReadEmailScopeSourceV12);
        await db.StoreQuotaSamplesV12Async([TelemetryRepository.CreateQuotaEnvelopeV12(
            Sample("primary", 300, 8, 40, null), legacy)]);
        var native = Observation('1', 8, 40) with { PrimaryResetsAtUnix = null,
            SecondaryWindowMinutes = 10080, SecondaryUsedPercent = 43 };
        var longer = Observation('2', 9, 48) with { PrimaryResetsAtUnix = null, PrimaryWindowMinutes = 10080 };
        var limit = Observation('3', 10, 51) with { PrimaryResetsAtUnix = null, LimitId = "premium" };
        var other = Observation('B', 11, 57) with { PrimaryResetsAtUnix = null };
        var unrelated = Observation('C', 12, 60) with { Source = "other-provider", PrimaryResetsAtUnix = null };
        await db.InsertCodexRateLimitObservationsAsync([limit, longer, native, other, unrelated]);
        await db.InsertCodexRateLimitAccountLinksAsync([Link(native,A,8,1), Link(longer,A,9,1),
            Link(limit,A,10,1), Link(other,B,11,1)]);
        var complete = await db.ReadQuotaForecastAsync(T(12), default);
        var missing = complete.UnanchoredReadings!;
        Check(missing.Count == 8 && complete.Unanchored?.Used == 57
            && missing.Where(r => r.Account is null).Select(r => r.Used).Order().SequenceEqual([13d,32d])
            && missing.Single(r => r.Account == legacy.AccountScopeHash) is { HasNativeAccountId: false, Used: 40 }
            && missing.Count(r => r.Account == A && r.HasNativeAccountId) == 4
            && missing.Single(r => r.Account == A && r.Window == "secondary").Used == 43
            && missing.Single(r => r.Limit == "premium").Used == 51
            && missing.Single(r => r.Account == B).Used == 57
            && complete.Readings.Count == 2 && complete.Readings.All(r => r.Reset == Reset),
            "Account domain, length, limit or slot was erased by an unrelated missing reset.");
        Console.WriteLine("PASS Q1: independent anonymous, legacy email, native accounts, limits, slots and lengths (8).");
    }

    private static async Task EvidenceClocksAsync(TelemetryRepository db, string root)
    {
        var session = Guid.NewGuid().ToString();
        var slow = Observation('1', 1, 10, session) with { FetchedAt = T(5), IngestedAt = Import.AddMinutes(4),
            SecondaryUsedPercent = 21, SecondaryWindowMinutes = 10080, SecondaryResetsAtUnix = Reset.ToUnixTimeSeconds(),
            CreditsBalanceText = "1", CreditsBalanceE10 = 10_000_000_000L, CreditsHasCredits = true, CreditsUnlimited = false };
        var early = slow with { SourceEventKey = new string('F',32), FetchedAt = T(4), IngestedAt = Import.AddMinutes(2) };
        var within = slow with { SourceEventKey = new string('2',32), FetchedAt = T(6) };
        var open = Observation('3', 0, 0);
        var twenty = Observation('4', 2, 20);
        await db.InsertCodexRateLimitObservationsAsync([slow, early, within, twenty, open]);
        var primary = Link(early,A,2,3);
        await db.InsertCodexRateLimitAccountLinksAsync([Link(slow,A,2,1), primary, Link(within,A,2,5),
            Link(open,A,0,0), Link(twenty,A,2,0)]);
        var path = Path.Combine(root,$"rollout-{session}.jsonl");
        var tracker = new CodexResponseLedgerTracker(path);
        var batch = new CodexResponseLedgerBatch();
        async Task AddCall(char key, int count, int tokens, string? model, CodexTurnSettingsSnapshot? settings)
        {
            var at = T(count);
            var usage = new TokenUsage(tokens,0,0,0,0,tokens);
            await db.InsertTokenSampleAsync(new TokenSample(key.ToString(), "codex", session, at, usage, usage,
                false, ProvenanceGrade.LocalExact)
            {
                LogicalEventKey = EventKeyFactory.CreateLogicalToken("codex",session,count), TokenOrdinal=count,
                SemanticFingerprint = EventKeyFactory.CreateTokenSemanticFingerprint(at,usage,usage,null)
            });
            batch.Responses.Add(new("codex", new string(key,64),key.ToString(),session,null,key.ToString(),
                null,at.AddSeconds(-3),path,count,1,usage,model,null,settings,"subagent",null,null,null));
            batch.Pairs.Add(new("codex",key.ToString(),session,at,count,path));
        }
        await AddCall('A',1,100,"served-a",new("served-a","priority",T(0),0));
        await AddCall('B',2,200,null,new("served-b","priority",T(5),0));
        batch.TurnContexts.Add(new("B",session,"served-c",null,T(7),path,3));
        tracker.Stats.RecordsSeen=2;
        tracker.Stats.FirstRecordAt=T(1).AddSeconds(-3);
        var insertedAfter = DateTimeOffset.UtcNow;
        await db.ApplyCodexResponseLedgerBatchAsync(tracker,batch,0,Start.UtcDateTime,false);
        var insertedBefore = DateTimeOffset.UtcNow;

        var before = await db.ReadQuotaForecastAsync(T(2),default);
        Check(before.Readings.Select(r=>r.Used).Order().SequenceEqual([0d,20d])
            && before.Calls.Single(c=>c.Tokens==100).PairedReset is null
            && before.Calls.Single(c=>c.Tokens==200) is { Model:"(unknown)",Tier:"unknown" },
            "F: a late poll, later setting or turn context leaked into the initial prefix.");
        var fetched = await db.ReadQuotaForecastAsync(T(4),default);
        Check(fetched.Calls.Single(c=>c.Tokens==100) is {Account:A,Model:"served-a",Tier:"fast",Subagent:true} call
            && call.AvailableAt==T(4) && call.PairedReset==Reset && fetched.Readings.Single(r=>r.Used==10).ResponseLag==TimeSpan.FromSeconds(3),
            "Pairing ignored the delayed poll or its native response.");
        var middle = await db.ReadQuotaForecastAsync(T(6),default);
        Check(middle.Calls.Single(c=>c.Tokens==200) is { Model:"served-b",Tier:"fast" } prior && prior.AvailableAt==T(5)
            && middle.Readings.Count==4 && middle.Balances.Count==2
            && middle.Readings.Where(r=>r.At==T(1)).All(r=>r.AvailableAt==T(4) && r.Fetched==T(4)),
            "A later same-source copy, including across shards, delayed a usable reading.");
        var replay = await db.ReadQuotaForecastAsync(T(8),default);
        Check(replay.Calls.Single(c=>c.Tokens==200) is { Model:"served-c", Tier:"unknown" } amended && amended.AvailableAt==T(7),
            "An intervening turn context changed earlier tier evidence.");
        var offline = await db.ReadQuotaForecastAsync(T(8),default,live:true);
        Check(offline.Readings.Count==0 && offline.Balances.Count==0
            && offline.Calls.All(c=>!c.Subagent && c.Tier=="unknown" && c.Model=="(unknown)"),
            "A later real import was already online before its insertion time.");
        var imported = await db.ReadQuotaForecastAsync(Import.AddMinutes(3),default,live:true);
        Check(imported.Calls.Single(c=>c.Tokens==100).AvailableAt==Import.AddMinutes(3)
            && imported.Readings.Single(r=>r.Used==10).AvailableAt==Import.AddMinutes(3)
            && imported.Calls.Single(c=>c.Tokens==200).AvailableAt is { } recorded
            && recorded>=insertedAfter && recorded<=insertedBefore,
            "Native ingestion, attribution or response write time was omitted.");
        Console.WriteLine("PASS F: fetch +2/+4; setting +5, replacement +7; late ingestion and per-pair live visibility.");

        var changed = Observation('5', 1, 37, "different-session");
        var assertion = Link(changed,A,2,2);
        var conflicting = Link(changed,B,6,6);
        var undo = CodexRateLimitObservationExtractor.CreateAccountLink("observation",changed.SourceEventKey,null,B,
            CodexRateLimitAccountEvidence.AppServerAccountHash,null,T(8),Import.AddMinutes(8),"revokes",conflicting.LinkKey);
        await db.InsertCodexRateLimitObservationsAsync([changed]);
        await db.InsertCodexRateLimitAccountLinksAsync([assertion,conflicting,undo]);
        async Task<ForecastReading?> Find(DateTimeOffset cutoff, bool live=false) =>
            (await db.ReadQuotaForecastAsync(cutoff,default,live)).Readings.SingleOrDefault(x=>x.Used==37);
        Check((await Find(T(1)))?.Account is null && (await Find(T(3)))?.Account==A && await Find(T(7)) is null
            && (await Find(T(9)))?.AvailableAt==T(8) && (await Find(Import.AddMinutes(1),true))?.Account is null
            && (await Find(Import.AddMinutes(3),true))?.Account==A && await Find(Import.AddMinutes(7),true) is null
            && (await Find(Import.AddMinutes(9),true))?.AvailableAt==Import.AddMinutes(8),
            "An assertion, conflict or revocation crossed an origin on one of the clocks.");
        Console.WriteLine("PASS as-of scope: anonymous -> scoped -> conflict -> restored; no retrospective reassignment.");
    }

    private static async Task CrossShardAliasesAsync(TelemetryRepository db)
    {
        var late = Observation('1', 1, 20, "alias-one") with { FetchedAt = T(5) };
        var first = Observation('2', 1, 20, "alias-two") with { EquivalenceKey = late.EquivalenceKey, FetchedAt = T(2) };
        var otherHalf = first with { SourceEventKey = new string('D',32), FetchedAt = T(4) };
        var foreign = Observation('4', 3, 35, "unassigned");
        var email = CodexRateLimitObservationExtractor.CreateAccountLink("observation",foreign.SourceEventKey,
            null, A, TelemetryRepository.AccountReadEmailScopeSourceV12, null,T(3),T(3));
        await db.InsertCodexRateLimitObservationsAsync([otherHalf, late, first, foreign]);
        await db.InsertCodexRateLimitAccountLinksAsync([Link(late,A,1,1),Link(first,A,1,1),Link(otherHalf,A,1,2),email]);
        foreach (var (row, amount) in new[] { (late, 101), (first, 102) })
        {
            var usage = new TokenUsage(amount,0,0,0,0,amount);
            await db.InsertTokenSampleAsync(new TokenSample("token-" + amount, "codex", row.ThreadId!, T(1),
                usage, usage, false, ProvenanceGrade.LocalExact)
            {
                LogicalEventKey = EventKeyFactory.CreateLogicalToken("codex",row.ThreadId!,1), TokenOrdinal=1,
                SemanticFingerprint = EventKeyFactory.CreateTokenSemanticFingerprint(T(1),usage,usage,null)
            });
            await db.InsertQuotaSampleAsync("meter-" + amount, "codex", row.ThreadId, T(1),
                new QuotaWindow("primary",20,300,Reset,"pro",ProvenanceGrade.OfficialLive)
                    { Source=QuotaSources.CodexLocalJsonl, FetchedAt=row.FetchedAt });
        }
        var input = await db.ReadQuotaForecastAsync(T(6),default);
        Check(input.Readings.Count == 2 && input.Readings.Single(x => x.Used == 20).Fetched == T(2)
            && input.Readings.Single(x => x.Used == 35) is { Account: null, HasNativeAccountId: false }
            && input.Calls.Count == 2 && input.Calls.All(x => x.Account == A && x.PairedReset == Reset)
            && input.Calls.Single(x => x.Tokens==101).AvailableAt == T(5)
            && input.Calls.Single(x => x.Tokens==102).AvailableAt == T(2) && input.Gaps.Count == 0,
            "Equivalent observations must share one analysis row, not another thread's arrival or a legacy alias.");
        var contradictory = Observation('E',1,21,"alias-one") with { FetchedAt=T(7) };
        await db.InsertCodexRateLimitObservationsAsync([contradictory]);
        await db.InsertCodexRateLimitAccountLinksAsync([Link(contradictory,B,1,1)]);
        var conflict = await db.ReadQuotaForecastAsync(T(8),default);
        Check(conflict.Calls.Single(c => c.Tokens==101) is { Account:null, PairedReset:null }
            && conflict.Calls.Single(c => c.Tokens==102).Account==A && conflict.Gaps.Contains(T(1))
            && conflict.Readings.Any(r => r.Account==B && r.Used==21),
            "Competing account evidence was assigned by key order.");
        var duplicate = input.Readings.Single(x => x.Used == 20);
        List<ForecastReading> copies = [duplicate with { AvailableAt=T(6) },
            duplicate with { Fetched=T(3), AvailableAt=T(4) }];
        TelemetryRepository.DeduplicateLegacyRollout(copies);
        Check(copies.Single().Fetched == T(3) && copies[0].AvailableAt == T(4),
            "The legacy duplicate winner must be an actual earliest usable row, not a mixture of two clocks.");
        Console.WriteLine("PASS one winner across shards; per-thread aliases, domain mismatch, contradictory pairing and legacy copies.");
    }

    private static void Check(bool condition,string message)
    {
        if(!condition) throw new InvalidOperationException(message);
    }
}
