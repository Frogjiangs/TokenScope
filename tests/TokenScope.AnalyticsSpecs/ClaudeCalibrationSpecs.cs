using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Analytics;
using TokenScope.Core.Analytics.Joint;
using TokenScope.Core.ClaudeCode.Calibration;
using TokenScope.Core.ClaudeCode.Forecast;
using TokenScope.Core.Domain;

internal static class ClaudeCalibrationSpecs
{
    private static DateTimeOffset T(double seconds) => DateTimeOffset.UnixEpoch.AddSeconds(seconds);
    private static void Check(bool ok, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(ok))] string? why = null)
    {
        if (!ok) throw new InvalidOperationException(why);
    }

    private static void Equal(double actual, double expected) => Check(Math.Abs(actual - expected) < 1e-9);

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static string FreshPath() => Path.Combine(Directory.CreateTempSubdirectory("joint-claude-").FullName, "meter.db");
    private static readonly ClaudeRule Fixed = new("fixed", "rule", "v1", "b", "standard", "a", 1.25);
    private static readonly ClaudeRule Rolling = new("rolling", "rule", "v1", "b", "standard", "a");

    private static ClaudeChargeBranch Branch(string id, double from, double to, bool applies = true) =>
        new(id, "plan", null, T(from), T(to), applies, applies ? T(from) : null, applies ? T(to) : null);

    private static ClaudeDebit Call(string key, double at, string model, decimal units,
        double visible, params ClaudeChargeBranch[] paths)
    {
        if (paths.Length == 0) paths = [Branch("settled", at, at)];
        return new(key, T(at), T(visible), T(visible), 1, 1, model, "standard", model,
            new((long)(100 * units), 0, 0, 0, 0), false, "test-price", units,
            paths.All(b => b.Applies) ? "plan" : "possible", paths.All(b => b.Applies), paths);
    }

    // A has beta=.5, B=.4. The issued clock is second 10, effective target
    // second 20 (even if collected at 22). Only the supplied right-hand
    // independent label can turn the actual mixed-pool result into a vote.
    private static ClaudePoolSlice Pool(int index, double now, string kind = "weekly_all", bool live = true,
        string regime = "r1", bool independent = true, bool lateFrame = false, bool tail = false,
        ClaudeDebit? extra = null, double endLevel = 30)
    {
        int start = index * 100, reset = start + 100;
        var window = $"{kind}-{index}";
        var info = new ClaudePoolId("acct", "org", "plan", regime, kind, "all",
            kind == "five_hour" ? 300 : 10080, kind, window, T(start), T(reset), []);
        var evidence = new List<ClaudeMeterEvidence>();
        var levels = new List<ClaudeEndpoint>();
        var calls = new List<ClaudeDebit>();
        void Level(int seconds, double value, bool proven = true)
        {
            var at = start + seconds;
            var fetched = at + (lateFrame && seconds == 20 ? 2 : 0);
            if (fetched > now) return;
            var key = $"{window}:level:{seconds}";
            var watermark = $"{key}:water";
            var close = $"{key}:closed";
            var point = new JointReading(T(fetched), (int)value, "precise", value, value,
                Earliest: T(at), Latest: T(at));
            var closed = seconds == 20 && now >= reset;
            if (proven)
                evidence.Add(new(watermark, "watermark", key, "source", "acct", "org", T(fetched), T(fetched))
                    { Through = T(seconds == 20 ? start + 18 : at) });
            if (closed) evidence.Add(new(close, "window_close", key, "source", "acct", "org", T(reset), T(reset)));
            levels.Add(new(key, key, T(fetched), T(at), T(fetched), value, value, value, 100, 1, point,
                false, true, true, false, proven, proven ? [watermark] : [], closed ? [close] : []));
        }
        Level(0, 0); Level(5, 10); Level(10, 20); Level(20, endLevel);
        if (tail) Level(30, endLevel, false);
        if (now >= start + 3) calls.Add(Call($"{window}:a", start+3, "a", 20, start+3));
        if (now >= start + 7) calls.Add(Call($"{window}:b", start+7, "b", 25, start+7));
        if (extra is not null && extra.VisibleAt <= T(now)) calls.Add(extra);
        var target = $"{window}:target";
        if (now >= start + 19)
            calls.Add(Call(target, start+19, "b", 25, start+19, Branch("right", start+20, start+20)));
        if (independent && now >= start + 20)
            evidence.Add(new($"{window}:truth", "independent_debit", target, "source", "acct", "org",
                T(start+20), T(start+20))
            {
                LimitId = kind, Model = "b", Tier = "standard", Start = T(start+10), End = T(start+20),
                Source = "independent", Points = 10, UsageKeys = [target]
            });
        var rows = calls.Where(x => x.Possible).ToArray();
        var usage = rows.Select(c => new JointUsage(c.At, c.Column, c.Required ? (double)c.Units!.Value : 0,
            (double)c.Units!.Value, c.Parts.Total, c.Branches.Where(b => b.Applies).Min(b => b.FromAt),
            c.Branches.Where(b => b.Applies).Max(b => b.To))).ToArray();
        var raw = new JointWindow("a", levels.Select(r => r.Reading).ToArray(), usage, [],
            ResetAt: T(start), Opening: new(0, 0));
        var segment = new ClaudeSegment(window, levels.Select(r => r.Key).ToArray(),
            rows.Select(x => x.Key).ToArray(), [], raw, new Dictionary<string, double> { ["a"] = 1, ["b"] = 1 }, null);
        return new(info, T(now), T(now), live, now < reset ? "active" : "closed", window, levels.ToArray(),
            calls.ToArray(), [], [], [segment], evidence.ToArray(), Estimate.Exact(2.5))
        {
            Display = new(9000, 900000, Estimate.Exact(2.5), Estimate.Exact(250), Estimate.Exact(20000),
                Estimate.Exact(80d/360), [new("b", "standard", "active", 10000, Estimate.Exact(250), null, null)])
        };
    }

    private static ClaudeForecastRun Run(params ClaudePoolSlice[] pools)
    {
        var p = pools[^1];
        return new(new(p.T, p.K, p.Live ? "live" : "retrospective", [], new Dictionary<string, object>()), pools);
    }

    private static ClaudeOrigin Issue(ClaudeClock clock, ClaudePoolSlice p, ClaudeRule[]? rules = null) =>
        clock.Freeze(p, [], [], rules, p.T) ?? throw new InvalidOperationException("No frozen origin.");

    private static ClaudeTrainingCatalog Trained(double at, string kind = "weekly_all")
    {
        var prior = ClaudeCalibrationSpans.Capture(Pool(0, at, kind)).Single(s => s.Kind == "window");
        return new([new(1, T(101), prior)]);
    }

    internal static Task SettlementAsync()
    {
        foreach (var kind in new[] { "five_hour", "weekly_all" })
        {
            var clock = new ClaudeClock(Trained(110, kind));
            var origin = Issue(clock, Pool(1,110,kind), [Fixed]);
            var trial = origin.Candidates.Single();
            Check(origin.Ineligible is null && trial.AppliedK == 1.25);
            var contested = Call("late",109.5,"b",10,119,Branch("pool",113,120),Branch("else",121,124,false));
            ClaudeAssessment Score(ClaudeDebit row, string horizon = "next10", ClaudeTrial? candidate = null)
            {
                var p = Pool(1,200,kind, lateFrame: true, tail: true, extra: row);
                return clock.Earn(origin,p,horizon,T(200),T(200),candidate);
            }
            var pending = Score(contested);
            Check(pending.Status == "unresolved_target" && pending.Score is null);
            Check(pending.Settlement!.Necessary.Length == 1 && pending.Settlement.Possible.Length == 2 &&
                pending.Settlement.Pending.Single() == "late");
            Check(Score(contested, "toWindowEnd").Status == "unresolved_target");
            Check(Score(contested, candidate: trial).Score is null);
            foreach (var resolution in new[]
            {
                contested with { Branches = [Branch("else",113,120,false)] },
                contested with { Branches = [Branch("paid",113,120,false) with { Payment = "credits" }] },
                contested with { FactRevision=3, VisibleAt=T(119.5), Branches=[Branch("after",121,124),Branch("paid",121,124,false)] }
            })
            {
                var positive = Score(resolution);
                Check(positive.Score is { Hit:true, SignedError:0, Tokens:2500, Units:25 });
                Equal(positive.Score!.JointPoints!.Value,10);
                Check(positive.Score.End == T(120));
                var window = Score(resolution, "toWindowEnd");
                Check(window.Score!.End == T(120) && window.Score.ClosureKeys.Length == 1);
                var vote = Score(resolution, candidate:trial).Score!.Pairs.Single();
                Equal(vote.CardPoints,12.5); Equal(vote.CandidatePoints,10);
            }
            var inflight = Call("inflight",109,"b",5,109,Branch("first",113,114),Branch("second",116,119));
            var frozen = Issue(clock,Pool(1,110,kind,extra:inflight));
            var settled = clock.Earn(frozen,Pool(1,120,kind,extra:inflight),"next10",T(120),T(120));
            Check(settled.Score is { Units:30 } && settled.Score.UsageKeys.Count(k=>k=="inflight")==1);
            var straddles = inflight with { Branches=[Branch("first",113,114), Branch("second",121,122)] };
            Check(clock.Earn(frozen,Pool(1,122,kind,extra:straddles),"next10",T(122),T(122)).Status=="unresolved_target");
        }
        return Task.CompletedTask;
    }

    internal static Task ClocksAsync()
    {
        var clock = new ClaudeClock(Trained(110));
        var p = Pool(1,110);
        var origin = Issue(clock, p, [Rolling]);
        var trial = origin.Candidates.Single();
        Equal(trial.AppliedK,1.25);
        var current = Pool(1,120);
        ClaudeAssessment Evaluate(ClaudePoolSlice x, ClaudeOrigin? j = null) =>
            clock.Earn(j ?? origin,x,"next10",T(120),T(120));
        Check(Evaluate(current).Score is { SignedError:0, TokenError:0, Hit:true });
        Check(Evaluate(current with { Id=current.Id with { Reset=T(200.5) } }).Score is not null);
        var sameLevel=p with {Readings=[..p.Readings,p.Readings.Last() with
            { Key="preview",At=T(109),EffectiveAt=T(109),Proven=false,WatermarkKeys=[] }] };
        Check(Issue(clock,sameLevel,[Fixed]).Candidates.Length==1);
        var reprice=p with {Calls=p.Calls.Select(x=>x with {PriceVersion="updated"}).ToArray()};
        Check(Issue(clock,reprice,[Fixed]).Candidates.Length==0);
        Check(clock.Earn(origin,current,"toWindowEnd",T(120),T(120)).Status=="window_not_closed");
        Check(Evaluate(current,origin with { IssuedRecordedAt=T(120) }).Status=="clock_order");
        Check(Evaluate(current,origin with { TrainedThrough=T(111) }).Status=="clock_order");
        Check(Evaluate(current with { Id=current.Id with { OrgKey="different" } }).Status=="wrong_partition");
        Check(Evaluate(current with { Id=current.Id with { Scope="different" } }).Status=="wrong_partition");
        Check(Evaluate(current with { Evidence=current.Evidence.Where(e => e.At != T(120)).ToArray() }).Status=="no_exact_end");
        Check(Evaluate(current with { Evidence=current.Evidence.Where(e => e.At != T(110)).ToArray() }).Status=="no_origin_witness");
        var changed = current.Calls.Select((x,i)=>i==0 ? x with { Units=19 } : x).ToArray();
        Check(Evaluate(current with { Calls=changed }).Status=="corrected_prefix");
        var equivalent = current.Calls.Select(x=>x with { FactRevision=3,DecisionRevision=5 }).ToArray();
        Check(Evaluate(current with { Calls=equivalent }).Score is not null);
        var hole = new ClaudeGap("external","external",T(120),T(123),true);
        Check(Evaluate(current with { Gaps=[hole] }).Score is not null);
        Check(Evaluate(current with { Gaps=[hole with { Earliest=T(119) }] }).Status=="contaminated_truth");
        var unpriced = current.Calls.Select((x,i)=>i==2 ? x with { Units=null } : x).ToArray();
        Check(Evaluate(current with { Calls=unpriced }).Status=="not_comparable");
        Check(Evaluate(Pool(1,120,endLevel:31)).Score?.Outcome=="censored");
        Check(clock.Earn(origin,Pool(1,120,independent:false),"next10",T(120),T(120),trial).Status=="not_independent");
        Check(clock.Earn(origin,current,"next10",T(120),T(120),trial with { AppliedK=99 }).Score is null);
        Check(clock.Earn(origin,current,"next10",T(120),T(120),
            trial with { Rule=trial.Rule with { Reference="b" } }).Score is null);
        var unpaid = Call("x",109,"b",25,109,Branch("possibly",109,110),Branch("else",121,124,false));
        Check(Issue(clock,Pool(1,110,extra:unpaid)).Ineligible is not null);
        return Task.CompletedTask;
    }

    internal static async Task PersistenceAsync()
    {
        await EligibilityAcrossRestarts();
        var path = FreshPath();
        var time = new Clock { Now=T(110) };
        ClaudeCalibrationService Restart() => new(path,time,[Fixed]);
        await Restart().ProcessAsync(Run(Pool(0,110),Pool(1,110)));
        await Restart().ProcessAsync(Run(Pool(0,110),Pool(1,110)));
        time.Now=T(200);
        var input = Run(Pool(0,200),Pool(1,200,lateFrame:true,tail:true));
        var result = (await Restart().ProcessAsync(input))["weekly_all-1"];
        Check(result.Quality.ClosedWindows==2 && result.Quality.Next10 is { Hits:1,Tests:1 } &&
            result.Quality.ToWindowEnd is { Hits:1,Tests:1 } && result.Quality.Promoted.Length==0);
        Check((await Restart().ProcessAsync(input))["weekly_all-1"].Quality.Next10.Tests==1);
        var retrospective = await Restart().ProcessAsync(Run(Pool(1,200,live:false)));
        Check(retrospective["weekly_all-1"].Quality.Next10.Tests==0);
        using var db = await new ClaudeCalibrationStore(path).OpenAsync(false,default);
        var stream = ClaudePartition.Stream(input.Pools.Last().Id);
        var frozen = db.Read<ClaudeOrigin>(ClaudeBook.Journal,stream,T(200),T(200),default);
        var scores = db.Read<ClaudeScore>(ClaudeBook.Scores,stream,T(200),T(200),default);
        Check(frozen.Count==1 && frozen[0].Value.Prefix!.SettledKeys.Length==2);
        Check(scores.Count==3 && scores.All(s=>s.Value.ForecastId==frozen[0].Value.Id));
        Check(db.Read<ClaudeScore>(ClaudeBook.Scores,stream,T(200),T(199),default).Count==0);
        // Only the per-request evidence group changed; this must not
        // create a new calibration revision on every cache refresh.
        time.Now=T(200.5);
        var refresh=Pool(1,200.5,lateFrame:true,tail:true);
        refresh=refresh with { SourceKey="refresh",Segments=[refresh.Current! with { SourceKey="refresh" }] };
        await Restart().ProcessAsync(Run(refresh));
        Check(db.Read<ClaudeSpan>(ClaudeBook.Spans,stream,T(200.5),T(200.5),default,history:true)
            .Count(x=>x.Value.Window==refresh.WindowKey && x.Value.Kind=="window")==1);
        var id = scores[0].RowId;
        time.Now=T(201);
        var revision = Pool(1,201,lateFrame:true,tail:true);
        revision = revision with { Calls=revision.Calls.Select(x=>x with { Units=x.Units+1 }).ToArray() };
        var invalid = await Restart().ProcessAsync(Run(revision));
        Check(invalid["weekly_all-1"].Quality.Next10.Tests==0);
        var again = await Restart().ProcessAsync(Run(revision));
        Check(again["weekly_all-1"].Quality.ToWindowEnd.Tests==0);
        Check(db.Read<ClaudeScore>(ClaudeBook.Scores,stream,T(201),T(201),default).First().RowId==id);
        Check(db.Read<ClaudeCalibrationEvent>(ClaudeBook.Events,stream,T(201),T(201),default).Count==3);
        var then = db.Read<ClaudeSpan>(ClaudeBook.Spans,stream,T(201),T(200),default)
            .Single(x=>x.Value.Window=="weekly_all-1"&&x.Value.Kind=="window");
        var latest = db.Read<ClaudeSpan>(ClaudeBook.Spans,stream,T(201),T(201),default)
            .Single(x=>x.Value.Window=="weekly_all-1"&&x.Value.Kind=="window");
        Check(then.Value.Units==70 && latest.Value.Units==73 && then.RowId!=latest.RowId);
        Check(db.Read<ClaudeSpan>(ClaudeBook.Spans,stream,T(201),T(201),default,history:true)
            .Count(x=>x.Value.Id==then.Value.Id)==2);
        using var con = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource=path,Pooling=false }.ToString());
        con.Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText="SELECT COUNT(*) FROM sqlite_master WHERE type='trigger' AND name LIKE 'claude_quota_%_immutable_%'";
        Check((long)cmd.ExecuteScalar()! == 12);
        cmd.CommandText="INSERT INTO claude_quota_forecast_scores SELECT * FROM claude_quota_forecast_scores LIMIT 1";
        try { cmd.ExecuteNonQuery(); throw new InvalidOperationException("Duplicate receipt accepted."); }
        catch(SqliteException ex) when (ex.SqliteExtendedErrorCode==1811 && ex.Message.Contains("append-only")) { }
        cmd.CommandText="SELECT COUNT(*) FROM claude_quota_forecast_scores";
        Check((long)cmd.ExecuteScalar()! == 3);
    }

    private static async Task EligibilityAcrossRestarts()
    {
        // Same ledger, two polling cadences. The late charge first acquires
        // incompatible routes, then a new effective revision proves it lies
        // after the target. A missing row or reappearance of v1 proves nothing.
        foreach (var early in new[] { true, false })
        {
            var path = FreshPath();
            var time = new Clock();
            var stream = ClaudePartition.Stream(Pool(1, 110).Id);
            var late = Call("late", 109.5, "b", 10, 118.5,
                Branch("later", 121, 124), Branch("else", 121, 124, false));
            var conflict = late with { FactRevision = 2, DecisionRevision = 2, RecordedAt = T(121), VisibleAt = T(121),
                Branches = [Branch("possible", 113, 120), Branch("else", 121, 124, false)] };
            var resolution = late with { FactRevision = 3, DecisionRevision = 3, RecordedAt = T(122), VisibleAt = T(122) };
            async Task CheckAt(double second, ClaudeDebit? extra, int hits)
            {
                time.Now = T(second);
                var service = new ClaudeCalibrationService(path, time, [Fixed]);
                var run = Run(Pool(0, second), Pool(1, second, extra: extra));
                var view = (await service.ProcessAsync(run))["weekly_all-1"].Quality;
                Check(view.Next10.Hits == hits && view.Next10.Tests == hits);
                if (second >= 200) Check(view.ToWindowEnd.Tests == hits);
                Check(view.Promoted.Length == 0);
            }
            await CheckAt(110, null, 0);
            if (early) await CheckAt(120, late, 1);
            await CheckAt(121, conflict, 0);
            await CheckAt(121, conflict, 0);
            await CheckAt(121.25, null, 0);
            await CheckAt(121.5, late, 0);
            // Changing only attribution while a conflicting raw copy rotates
            // does not supply a new settlement declaration.
            await CheckAt(121.75, resolution with { FactRevision=2, RecordedAt=T(121), VisibleAt=T(121.75) }, 0);
            await CheckAt(122, resolution, 1);
            await CheckAt(122, resolution, 1);
            await CheckAt(200, resolution, 1);
            using var db = await new ClaudeCalibrationStore(path).OpenAsync(false, default);
            var receipts = db.Read<ClaudeScore>(ClaudeBook.Scores, stream, T(200), T(200), default)
                .Where(s => s.Value.Horizon == "next10").ToArray();
            Check(receipts.Length == 2 && receipts.All(s => s.RecordedAt == T(early ? 120 : 122)));
            Check(receipts.Count(s => s.Value.RuleIdentity != null) == 1);
            var events = db.Read<ClaudeCalibrationEvent>(ClaudeBook.Events, stream, T(200), T(200), default)
                .Select(e => e.Value).ToArray();
            Check(events.Length == 4);
            Check(events.Count(e => e.State == (early ? "revoked" : "pending")) == 2);
            Check(events.Count(e => e.State == (early ? "restored" : "qualified")) == 2);
            var raw = receipts.Select(s => s.Value).ToArray();
            Check(ClaudeScoreEligibility.Active(raw, events, T(120)).Length == (early ? 2 : 0));
            Check(ClaudeScoreEligibility.Active(raw, events, T(121)).Length == 0);
            Check(ClaudeScoreEligibility.Active(raw, events, T(122)).Length == 2);
            foreach (var last in events.Where(e => e.At == T(122)))
            {
                var first = events.Single(e => e.Id == last.Eligibility!.Previous);
                Check(first.At == T(121) && first.RuleIdentity == last.RuleIdentity);
                Check(first.Eligibility!.Claims.Single().FactRevision == 2);
                Check(last.Eligibility!.Claims.Single().FactRevision == 3);
            }
            // Another later conflict starts a new chain on the same two
            // immutable receipts; an old "restore" cannot discharge it.
            var again = conflict with { FactRevision=4, DecisionRevision=4, RecordedAt=T(201), VisibleAt=T(201) };
            await CheckAt(201, again, 0);
            await CheckAt(202, null, 0);
            await CheckAt(203, resolution with { FactRevision=5, DecisionRevision=5, RecordedAt=T(203), VisibleAt=T(203) }, 1);
            Check(db.Read<ClaudeScore>(ClaudeBook.Scores, stream, T(203), T(203), default).Count == 3);
        }
        await DeferredClosure();
    }

    private static async Task DeferredClosure()
    {
        var path = FreshPath();
        var clock = new Clock();
        async Task<ClaudeForecastQuality> Poll(double now, ClaudeDebit? extra, bool label = true)
        {
            clock.Now = T(now);
            var run = Run(Pool(0, now),Pool(1, now, independent: label, extra: extra));
            return (await new ClaudeCalibrationService(path, clock, [Fixed]).ProcessAsync(run))["weekly_all-1"].Quality;
        }
        var contested = Call("extra", 109.5, "b", 10, 121, Branch("pool", 113, 120), Branch("else", 121, 124, false));
        await Poll(110, null);
        await Poll(121, contested);
        var missing = await Poll(200, null);
        Check(missing.Next10.Tests == 0 && missing.ToWindowEnd.Tests == 0);
        var verified = contested with { FactRevision = 2, RecordedAt = T(201), VisibleAt = T(201),
            Branches = [Branch("later", 121, 124), Branch("else", 121, 124, false)] };
        var restored = await Poll(201, verified);
        Check(restored.Next10.Hits == 1 && restored.ToWindowEnd.Hits == 1);

        // An independent label can first arrive after the aggregate score.
        path = FreshPath();
        await Poll(110, null);
        await Poll(120, null, false);
        await Poll(121, null);
        using var db = await new ClaudeCalibrationStore(path).OpenAsync(false, default);
        var stream = ClaudePartition.Stream(Pool(1, 121).Id);
        var rows = db.Read<ClaudeScore>(ClaudeBook.Scores, stream, T(121), T(121), default);
        Check(rows.Count == 2 && rows.Single(x => x.Value.RuleIdentity != null).RecordedAt == T(121));
    }

    internal static async Task PromotionAsync()
    {
        var path = FreshPath();
        var clock = new Clock();
        ClaudeForecastRun AsOf(int now, int index) => Run(Enumerable.Range(0,index+1).Select(i => Pool(i,now)).ToArray());
        ClaudeCalibrationService Service(ClaudeApproval[]? approval=null, ClaudeRule? rule=null) =>
            new(path,clock,[rule ?? Fixed],approval);
        for (var i=1; i<=3; i++)
        {
            clock.Now=T(100*i+10);
            await Service().ProcessAsync(AsOf(100*i+10,i));
            clock.Now=T(100*i+20);
            await Service().ProcessAsync(AsOf(100*i+20,i));
        }
        clock.Now=T(400);
        var quality=(await Service().ProcessAsync(AsOf(400,3)))["weekly_all-3"].Quality;
        Check(quality.ClosedWindows==4 && quality.Next10.Tests==3 && quality.ToWindowEnd.Tests==3);
        var candidate=quality.Candidates.Single();
        Check(candidate is { Windows:3, Pairs:3, PairWins:3, WindowWins:3, Status:"candidate" });
        Equal(candidate.Gain,25); Equal(candidate.GainLow90,25); Equal(candidate.WindowSignP,.25);
        Check(quality.Promoted.Length==0);
        var changed=(await Service(rule:Fixed with { FixedK=99 }).ProcessAsync(AsOf(400,3)))["weekly_all-3"];
        Check(changed.Quality.Candidates.Length==0 && changed.Quality.Promoted.Length==0);
        var stream = ClaudePartition.Stream(Pool(3,400).Id);
        using var db = await new ClaudeCalibrationStore(path).OpenAsync(false,default);
        var origins = db.Read<ClaudeOrigin>(ClaudeBook.Journal,stream,T(400),T(400),default)
            .ToDictionary(x=>x.Value.Id,x=>x.Value);
        var scores = db.Read<ClaudeScore>(ClaudeBook.Scores,stream,T(400),T(400),default)
            .Select(x=>x.Value).Where(x=>x.RuleIdentity is not null).ToArray();
        var windows = scores.Select(s=>s.Window).ToHashSet();
        var duplicate = scores[0] with { Id="same-label", RecordedAt=T(401) };
        var votes=ClaudeQuality.Votes([duplicate,..scores,..scores],origins,windows,T(400));
        Check(votes.Length==3 && votes.All(v=>v.Score.Id!="same-label"));
        var neg = votes.Select(v=>v with { Pair=v.Pair with { Card=0,Candidate=25,WorstGain=-25,BestGain=-25 } }).ToArray();
        Check(ClaudeQuality.Decide(neg,3) is { Demote:true,Promote:false });
        var approval = new ClaudeApproval(stream,"r1",Fixed.Identity,T(401),"approval");
        clock.Now=T(401);
        var active=(await Service([approval]).ProcessAsync(AsOf(401,3)))["weekly_all-3"].Quality;
        Check(active.Promoted.Single().Status=="promoted" && active.Candidates.Length==0);
        var promoted = db.Read<ClaudeCalibrationEvent>(ClaudeBook.Events,stream,T(401),T(401),default).Single().Value;
        Check(promoted.ScoreKeys.Length==3 && promoted.SpanKeys.Length==3 && promoted.SourceKeys.Single()=="approval");
        var revoke = approval with { At=T(402), EvidenceKey="cancel", Revokes=promoted.Id };
        clock.Now=T(402);
        var withdrawn=(await Service([revoke]).ProcessAsync(AsOf(402,3)))["weekly_all-3"].Quality;
        Check(withdrawn.Promoted.Length==0);
        var events=db.Read<ClaudeCalibrationEvent>(ClaudeBook.Events,stream,T(402),T(402),default);
        Check(events.Count==2 && events.Last().Value is { State:"revoked" } && events.Last().Value.Revokes==promoted.Id);
        clock.Now=T(410);
        var replay = await Service().ProcessAsync(Run(Pool(4,410,regime:"r2",live:false)));
        Check(replay["weekly_all-4"].Quality.Next10.Tests==0);
    }

    internal static Task SensitivityAsync()
    {
        var clock = new ClaudeClock(Trained(110));
        var j=Issue(clock,Pool(1,110),[Fixed]);
        var trial=j.Candidates.Single();
        var end=Pool(1,120);
        var broad=end with
        {
            Readings=end.Readings.Select(r=>r.EffectiveAt==T(120) ? r with { Exact=false,Low=28,High=32 } : r).ToArray(),
            Evidence=end.Evidence.Select(e=>e.Kind=="independent_debit" ? e with { Resolution=2 } : e).ToArray()
        };
        var row=clock.Earn(j,broad,"next10",T(120),T(120),trial).Score!;
        Check(row.Outcome=="partial");
        var pair=row.Pairs.Single();
        Check(pair.Card>pair.Candidate && pair.WorstGain<0 && pair.BestGain>0);
        var votes=Enumerable.Range(0,3).Select(i=>new ClaudeVote(j,row with { Window=i.ToString() },trial,pair)).ToArray();
        var decision=ClaudeQuality.Decide(votes,3);
        Check(decision.NominalLow90>0 && decision.Evidence.GainLow90<0 && !decision.Promote);
        var baseRow=clock.Earn(j,end,"next10",T(120),T(120)).Score!;
        var samples=Enumerable.Range(1,19).Select(i=>baseRow with { Ratio=i }).ToArray();
        var interval=ClaudeClock.Band(samples,"next10",T(120));
        Check(interval.Count==19 && interval.Rank==2 && interval.Ratio!.Value.Low==2 && interval.Ratio.Value.High==18);
        Check(ClaudeClock.Band(samples,"toWindowEnd",T(120)).Count==0);
        Check(ClaudeClock.Band(samples,"next10",T(119)).Count==0);
        return Task.CompletedTask;
    }

    internal static async Task IsolationAsync()
    {
        var path=FreshPath();
        var time=new Clock { Now=T(110) };
        var service=new ClaudeCalibrationService(path,time);
        var p=Pool(1,110);
        await service.ProcessAsync(Run(Pool(0,110),p));
        var storage=new ClaudeCalibrationStore(path);
        using var db=await storage.OpenAsync(false,default);
        var stream=ClaudePartition.Stream(p.Id);
        var journal=db.Read<ClaudeOrigin>(ClaudeBook.Journal,stream,T(110),T(110),default).Single().Value;
        foreach (var other in new[] {p.Id with { AccountKey="other" }, p.Id with { OrgKey="other" },
                     p.Id with { Plan="other" }, p.Id with { LimitId="other" }, p.Id with { LimitKind="other" },
                     p.Id with { Scope="other" }, p.Id with { WindowMinutes=300 }, p.Id with { Members=["b"] }})
            Check(db.Read<ClaudeOrigin>(ClaudeBook.Journal,ClaudePartition.Stream(other),T(110),T(110),default).Count==0);
        using var historical=await storage.OpenAsync(true,default);
        Check(historical.Read<ClaudeOrigin>(ClaudeBook.Journal,stream,T(110),T(110),default).Count==0);
        Check(journal.Candidates.Single().Rule.Kind=="rolling");
        var unproven=Pool(1,110) with { Evidence=[],Readings=p.Readings.Select(x=>x with { Proven=false }).ToArray() };
        var j=Issue(new(new([])),unproven);
        Check(j.Ineligible=="no_origin_witness" && j.Candidates.Length==0);
        time.Now=T(210);
        var first=Pool(2,210,regime:"r2");
        var view=(await service.ProcessAsync(Run(Pool(1,210),first)))["weekly_all-2"];
        Check(view.Quality is { Source:"previous_regime", ClosedWindows:0, Borrowed:not null });
        Check(view.Quality.Next10.Tests==0 && view.Quality.Promoted.Length==0);
        time.Now=T(310);
        var second=Pool(3,310,regime:"r2");
        var own=(await service.ProcessAsync(Run(Pool(2,310,regime:"r2"),second)))["weekly_all-3"];
        Check(own.Quality.ClosedWindows==1 && own.Quality.Borrowed is null);
        var serialized=JsonSerializer.Serialize(own,ClaudeCalibrationStore.Json);
        Check(!serialized.Contains("usageKeys") && !serialized.Contains("factRevision") &&
            !serialized.Contains("scoringClock") && serialized.Contains("windowKey"));
    }
}
