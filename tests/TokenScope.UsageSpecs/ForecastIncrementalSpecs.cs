using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Analytics;
using TokenScope.Core.Domain;
using TokenScope.Core.Ingestion;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;

// A forecast service that keeps settled rows and closed windows must answer, at every moment and in every field,
// what a service that reads the whole ledger answers. The histories arrive in random batches: late, out of order,
// duplicated, withdrawn, reassigned, decided afterwards.
internal static class ForecastIncrementalSpecs
{
    // One model has a price all the time, the other one from the eighth day on.
    private static readonly DateTimeOffset Origin = new(2026, 12, 4, 0, 0, 0, TimeSpan.Zero);
    private const string A = "aa11111111", B = "bb22222222";

    public static async Task RandomHistoriesAsync()
    {
        // More seeds, or one of them, for a longer run by hand.
        var setting = Environment.GetEnvironmentVariable("TOKENSCOPE_FORECAST_SEEDS");
        var seeds = setting?.Split('-') is [var first, var last]
            ? Enumerable.Range(int.Parse(first), int.Parse(last) - int.Parse(first) + 1) : Enumerable.Range(1, 4);
        var reasons = new SortedDictionary<string, int>(StringComparer.Ordinal);
        int steps = 0, kept = 0, closed = 0;
        foreach (var seed in seeds)
        {
            var run = await RunAsync(seed);
            steps += run.Steps;
            kept += run.Kept;
            closed += run.Closed;
            foreach (var (reason, count) in run.Reasons) reasons[reason] = reasons.GetValueOrDefault(reason) + count;
            Console.WriteLine($"  seed {seed}: {run.Steps} moments, {run.Kept} from kept rows, {run.Closed} windows closed, whole: "
                + string.Join(", ", run.Reasons.Select(r => $"{r.Key} {r.Value}")));
        }
        Check(kept > steps / 3, $"Only {kept} of {steps} moments used kept rows.");
        Check(closed > 0, "No window was closed.");
        Check(reasons.ContainsKey("rows") && reasons.ContainsKey("links"), "The histories no longer reach settled rows.");
        Check(!reasons.Keys.Any(r => r.StartsWith("error", StringComparison.Ordinal)), "A closed window was asked for its calls.");
        Console.WriteLine($"PASS kept forecast: {steps} moments of random histories, {kept} from kept rows; whole reads: "
            + string.Join(", ", reasons.Select(r => $"{r.Key} {r.Value}")) + ".");
    }

    private static async Task<(int Steps, int Kept, int Closed, SortedDictionary<string, int> Reasons)> RunAsync(int seed)
    {
        var root = Directory.CreateTempSubdirectory("tokenscope-kept-forecast-");
        try
        {
            var random = new Random(seed);
            var path = Path.Combine(root.FullName, "ledger.db");
            var db = Open(path, static () => 0);
            await db.InitializeAsync(runAccountingQualityDiagnostic: false);
            var events = new History(random, seed).Events.OrderBy(e => e.Arrival).ToList();
            await using var writer = new Writer(db, path);
            var service = new QuotaForecastV2Service(db);
            var reasons = new SortedDictionary<string, int>(StringComparer.Ordinal);
            int next = 0, steps = 0, kept = 0;
            var end = Origin.AddDays(16);
            for (var time = Origin.AddDays(12); time < end; time += Pause(random))
            {
                var batch = events.Skip(next).TakeWhile(e => e.Arrival <= time).ToList();
                next += batch.Count;
                await writer.WriteAsync(batch.OrderBy(_ => random.Next()));
                // The clock is read before the snapshot. Rows can carry a
                // later one.
                var now = time.AddMilliseconds(-random.Next(4_000));
                var label = $"seed {seed}, moment {steps}, {now:O}";
                Same(await WholeAsync(db, now), await AskAsync(service, now), label + $" ({service.WholeRead ?? "kept rows"})");
                Check(service.NotKept is null, $"{label}: nothing could be kept ({service.NotKept}).");
                steps++;
                if (service.WholeRead is { } reason) reasons[reason] = reasons.GetValueOrDefault(reason) + 1;
                else kept++;
            }
            return (steps, kept, service.Kept.Windows, reasons);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }

    // Only Windows names the file behind a path. Elsewhere these cases, which also run there, say when it is another one.
    private static TelemetryRepository Open(string path, Func<int> file) => OperatingSystem.IsWindows() ? new(path)
        : new(path) { DatabaseIdentity = _ => "file " + file() };

    // One ledger at a time, asked again after every change.
    private sealed class Case(string root) : IAsyncDisposable
    {
        private const string Rollout = CodexRateLimitAccountEvidence.RolloutCreatorAccountHash;
        public string Path { get; } = System.IO.Path.Combine(root, "ledger.db");
        public TelemetryRepository Db { get; private set; } = null!;
        public Writer Writer { get; private set; } = null!;
        public QuotaForecastV2Service Service { get; private set; } = null!;
        public DateTimeOffset Now { get; set; } = Origin.AddDays(10);
        private int _number, _files;
        public static List<string> Failed { get; } = [];

        public static async Task<Case> OpenAsync(string root, string name, Func<Case, Writer, Task> setup)
        {
            var made = new Case(Directory.CreateDirectory(System.IO.Path.Combine(root, name)).FullName);
            made.Db = Open(made.Path, () => made._files);
            await made.Db.InitializeAsync(runAccountingQualityDiagnostic: false);
            // The collector does this when it starts, before it has anything to write.
            await made.Db.EnsureCodexRateLimitObservationSchemaAsync();
            made.Writer = new Writer(made.Db, made.Path);
            made.Service = new QuotaForecastV2Service(made.Db);
            try
            {
                await made.Writer.WriteAsync([new(made.Now, w => setup(made, w))]);
                await AskAsync(made.Service, made.Now);
                Check(made.Service.WholeRead == "first" && made.Service.Kept.Rows > 0, $"{name}: the first read keeps {made.Service.Kept}.");
                return made;
            }
            catch
            {
                await made.DisposeAsync();
                throw;
            }
        }

        public CodexRateLimitObservation Reading(DateTimeOffset at, double used, DateTimeOffset reset, string? session, string limit = "codex") => new()
        {
            SourceEventKey = $"{++_number * 7919:X32}", EquivalenceKey = $"{_number:X32}",
            Source = session is null ? CodexRateLimitObservationSources.CodexAppServer : CodexRateLimitObservationSources.CodexJsonl,
            ThreadId = session, OriginThreadId = session, EventOrdinal = _number, ObservedAt = at,
            ObservedAtRaw = at.UtcDateTime.ToString("O"), IngestedAt = at < Now ? at : Now, FetchedAt = session is null ? at : null,
            LimitId = limit, PlanType = "pro", PrimaryUsedPercent = used, PrimaryWindowMinutes = 10080,
            PrimaryResetsAtUnix = reset.ToUnixTimeSeconds()
        };

        public Task Response(Writer w, string id, DateTimeOffset at, string session, string turn, string? model = "gpt-6.2-sol",
            string print = "m", int input = 40_000) => w.Response(id, print, session, turn, at, at < Now ? at : Now,
                (input, 30_000, 0, 900, 100), model, null, "gpt-6.2-sol", "fast", at, "main");

        // A response with its count and the reading of that count, which comes a second later.
        public async Task Work(Writer w, DateTimeOffset at, double used, DateTimeOffset reset, string session,
            string model = "gpt-6.2-sol", int input = 40_000)
        {
            var id = $"r{++_number}";
            var counted = DateTimeOffset.FromUnixTimeMilliseconds(at.AddSeconds(1).ToUnixTimeMilliseconds());
            await Response(w, id, at, session, "t-" + session, model, input: input);
            await w.Pair(id, session, counted, _number);
            await w.Observation(Reading(counted, used, reset, session));
        }

        public CodexRateLimitAccountLink Page(string session, string account, DateTimeOffset at) =>
            CodexRateLimitObservationExtractor.CreateAccountLink("thread_page", session + "|", null, account, Rollout, null, at, at);

        public static CodexRateLimitAccountLink Withdraw(CodexRateLimitAccountLink link, DateTimeOffset at) =>
            CodexRateLimitObservationExtractor.CreateAccountLink(link.ScopeKind, link.ScopeRef, null, link.AccountScopeHash, link.EvidenceType,
                null, at, at, CodexRateLimitAccountEvidence.Revokes, link.LinkKey);

        /// <summary>
        /// Make one change. The answer has to depend on it (unless it need not), the kept rows have to be used or refused for
        /// the given reason, and the minute after they have to be used again.
        /// </summary>
        public async Task Expect(string name, string? reason, Func<Writer, Task>? change, bool matters = true, bool recovers = true)
        {
            try
            {
                await TryAsync(name, reason, change, matters, recovers);
            }
            catch (InvalidOperationException error)
            {
                // Go on from a whole read, so that one run names every case that fails.
                Failed.Add(error.Message);
                Service = new QuotaForecastV2Service(Db);
                await AskAsync(Service, Now);
            }
        }

        private async Task TryAsync(string name, string? reason, Func<Writer, Task>? change, bool matters, bool recovers)
        {
            Now = Now.AddMinutes(2);
            matters &= change is not null;
            var before = matters ? await WholeAsync(Db, Now) : default;
            if (change is not null) await Writer.WriteAsync([new(Now, change)]);
            var whole = await WholeAsync(Db, Now);
            if (matters) Check(Difference(before, whole, "result", 0) is not null, name + ": the case no longer changes the answer.");
            Same(whole, await AskAsync(Service, Now), $"{name} ({Service.WholeRead ?? "kept rows"})");
            Check(Service.WholeRead == reason, $"{name}: expected {reason ?? "kept rows"}, got {Service.WholeRead ?? "kept rows"}.");
            if (!recovers) return;
            Now = Now.AddMinutes(1);
            Same(await WholeAsync(Db, Now), await AskAsync(Service, Now), name + ", a minute later");
            Check(Service.WholeRead is null, $"{name}: a minute later the ledger was read whole ({Service.WholeRead}).");
        }

        // The files of a closed database, under another name or back again.
        public async Task MoveAsync(string from, string to, bool move)
        {
            if (move) _files++;
            await Writer.DisposeAsync();
            SqliteConnection.ClearAllPools();
            foreach (var part in new[] { "", "-wal", "-shm" })
            {
                if (File.Exists(to + part)) File.Delete(to + part);
                if (!File.Exists(from + part)) continue;
                if (move) File.Move(from + part, to + part);
                else File.Copy(from + part, to + part);
            }
            Writer = new Writer(Db, Path);
        }

        public ValueTask DisposeAsync() => Writer.DisposeAsync();
    }

    // Something about a row that a refresh no longer reads changes. Each case first
    // shows that the answer depends on it, and then that the kept rows give way.
    public static async Task EveryChangeAsync()
    {
        var root = Directory.CreateTempSubdirectory("tokenscope-kept-changes-");
        Case.Failed.Clear();
        try
        {
            foreach (var group in new Func<string, Task>[] { RowsAsync, AccountsAsync, WindowsAsync, ClocksAsync })
                try
                {
                    await group(root.FullName);
                }
                catch (Exception error)
                {
                    Case.Failed.Add($"{group.Method.Name} stopped: {error.Message}");
                }
            foreach (var failed in Case.Failed) Console.WriteLine("  " + failed);
            Check(Case.Failed.Count == 0, $"{Case.Failed.Count} cases failed.");
            Console.WriteLine("PASS kept forecast: every change to settled rows, links, accounts, windows, the file and the clock is noticed.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }

    // Sol was used in one round only. That round is measured whole or not at all: hour by hour past the moment when it is two
    // weeks old, a service that runs on and one that just started say the same number as before, until Sol has a newer round.
    public static async Task OldRoundAsync()
    {
        var root = Directory.CreateTempSubdirectory("tokenscope-old-round-");
        try
        {
            // The meter was reset by hand on days 6 and 12, and then came the end of a window.
            DateTimeOffset[] opened = [Origin, Origin.AddDays(6), Origin.AddDays(12), Origin.AddDays(19), Origin.AddDays(26)];
            string Session(int round) => "round-" + round;
            async Task Work(Case c, Writer w, DateTimeOffset at, bool sol)
            {
                var round = Array.FindLastIndex(opened, o => o <= at);
                var hour = (int)(at - opened[round]).TotalHours;
                // A point every four hours, of one model. Sol costs a quarter of Astra.
                await c.Work(w, at, hour / 4, opened[round].AddDays(7), Session(round), sol ? "gpt-6.2-sol" : "gpt-6.3-astra",
                    sol ? 2_400_000 : 600_000);
            }
            await using var ledger = await Case.OpenAsync(root.FullName, "old round", async (c, w) =>
            {
                for (var round = 0; round < opened.Length; round++)
                {
                    await w.Session(Session(round), "main", Origin);
                    await w.Source(Session(round), "main", Origin);
                    await w.Link(c.Page(Session(round), A, Origin));
                }
                for (var hour = 1; hour <= 240; hour++) await Work(c, w, Origin.AddHours(hour).AddMinutes(-1), sol: hour is > 24 and < 120);
            });
            var failures = new List<string>();
            static string Text((QuotaForecastV2 Snapshot, OpenAiPerModelCalibration? Fit) answer) =>
                answer.Snapshot.Capacity?.Models.FirstOrDefault(m => m.ModelId == "gpt-6.2-sol")?.Metered is { } sol
                    ? $"{sol.FullTokens / 1_000_000d:F0}M, ${sol.ApiRefRoundUsd}, {sol.Note}" : "nothing";
            string first = Text(await AskAsync(ledger.Service, ledger.Now)), before = first.Replace("上一轮", "较早一轮");
            Check(first.Contains("上一轮"), "The first round has no figure for Sol: " + first);
            int hours = 0, kept = 0;
            async Task Hour(bool sol, Func<string, bool> right, string expected)
            {
                ledger.Now = ledger.Now.AddHours(1);
                await ledger.Writer.WriteAsync([new(ledger.Now, w => Work(ledger, w, ledger.Now.AddMinutes(-1), sol))]);
                var shown = Text(await AskAsync(ledger.Service, ledger.Now));
                hours++;
                if (ledger.Service.WholeRead is null) kept++;
                var day = (ledger.Now - Origin).TotalDays;
                if (!right(shown)) failures.Add($"day {day:F2}: {shown} instead of {expected}");
                // A start in the middle of it, from the ledger alone.
                if (hours % 12 == 0 && Text(await AskAsync(new QuotaForecastV2Service(ledger.Db), ledger.Now)) is var started && started != shown)
                    failures.Add($"day {day:F2}: {started} after a start, {shown} without one");
            }
            // Not at the very moment when a window ends: then nothing is current.
            ledger.Now = ledger.Now.AddMinutes(30);
            while (ledger.Now < Origin.AddDays(21)) await Hour(false, t => t == first || t == before, before);
            // Sol again, in the round that began on day 19. As soon as it has enough of its own, that round counts.
            var newer = false;
            while (ledger.Now < Origin.AddDays(24)) await Hour(true, t => (newer |= !t.Contains("一轮的")) ? t != "nothing" && !t.Contains("一轮的") : t == before, "its own");
            Check(newer, "The newer round never had a figure of its own.");
            // Then nothing for longer than two weeks. Polls go on, and they name a window that has not begun.
            var last = "";
            for (var half = 0; half < 40; half++)
            {
                ledger.Now = ledger.Now.AddHours(12);
                var poll = ledger.Reading(ledger.Now, 0, ledger.Now.AddDays(7), null);
                await ledger.Writer.WriteAsync([new(ledger.Now, async w =>
                {
                    await w.Observation(poll);
                    await w.Link(CodexRateLimitObservationExtractor.CreateAccountLink("observation", poll.SourceEventKey, null, A,
                        CodexRateLimitAccountEvidence.AppServerAccountHash, null, ledger.Now, ledger.Now));
                })]);
                var shown = Text(await AskAsync(ledger.Service, ledger.Now));
                if (half == 0) last = shown;
                if (shown != last || !shown.Contains("上一轮")) failures.Add($"{(half + 1) / 2d} days without a call: {shown} instead of {last}");
                if (half % 5 == 0 && Text(await AskAsync(new QuotaForecastV2Service(ledger.Db), ledger.Now)) is var started && started != shown)
                    failures.Add($"{(half + 1) / 2d} days without a call: {started} after a start, {shown} without one");
            }
            Check(kept > hours * 3 / 4, $"Only {kept} of {hours} hours used kept rows.");
            foreach (var failure in failures.Take(12)) Console.WriteLine("  " + failure);
            Check(failures.Count == 0, $"{failures.Count} answers in {hours} hours and 20 days say something else about a round that is over.");
            Console.WriteLine($"PASS an old round: {hours} hours, {kept} from kept rows, all say {before}; then {last}");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }

    private static async Task RowsAsync(string root)
    {
        var start = Origin.AddDays(10);
        DateTimeOffset Then(double hours) => start.AddHours(-hours);
        var reset = Origin.AddDays(15);
        await using var ledger = await Case.OpenAsync(root, "rows", async (c, w) =>
        {
            foreach (var session in new[] { "first", "second", "third" })
            {
                await w.Session(session, "main", Origin);
                await w.Source(session, "main", Origin);
                await w.Link(c.Page(session, A, Origin));
            }
            // Two finished rounds of four days and the running one.
            for (var hour = 1; hour < 240; hour++)
                await c.Work(w, Origin.AddHours(hour), hour % 96 / 4, Origin.AddDays(7 + hour / 96 * 4), new[] { "first", "second", "third" }[hour / 96]);
            // Charged to another limit, which only its count tells.
            await c.Response(w, "unpaired", Then(5), "third", "t-third");
            await w.Observation(c.Reading(Then(5).AddSeconds(2), 1, reset, "third", "base_model_inference"));
            await c.Response(w, "unnamed", Then(6), "third", "t-late", model: null);
            // A response in two rollouts. The copy that does not count has the count, and its file says nothing about that time.
            await c.Response(w, "twice", Then(6.5), "third", "t-third", print: "a");
            await c.Response(w, "twice", Then(6.5), "copied", "t-copied", model: null, print: "z");
            await w.Pair("twice", "copied", Then(6.5).AddSeconds(1), 1);
            await w.Sample("beside", "copied", 1, Then(6.5).AddSeconds(1), 40_900, 40_000, 900, baseline: false);
            await w.LegacyReading("undecided", null, Then(7.5), 9, 10080, reset);
            await w.LegacyReading("unadmitted", "third", Then(7.2), 9, 10080, reset);
            await w.Sql("DELETE FROM quota_sample_admissions WHERE event_key='unadmitted'");
            await w.LegacyReading("older", "third", Then(7.7), 8, 10080, reset, epoch: 0);
            await w.Sample("gap", "third", 900, Then(8.5), 5_000, 0, 0, baseline: true);
            await w.Observation(c.Reading(Then(9.5), 9, reset, null) with { SourceEventKey = new string('E', 32) });
            // Counters without responses: a session of its own, and the last turn of another.
            await w.Session("counted", "subagent", Origin);
            await w.Sql("INSERT INTO codex_model_events VALUES (1,'counted',$0,'gpt-6.2-sol','fast')", Text(Then(20)));
            await w.Sample("lone", "counted", 1, Then(10.5), 2_000, 1_900, 100, baseline: false);
            await w.Sample("lone-older", "counted", 2, Then(10.2), 3_000, 900, 100, baseline: false);
            await w.Sql("UPDATE token_samples SET quality_epoch=0 WHERE event_key='lone-older'");
            // A session whose responses cover its counters.
            await w.Session("covered", "main", Origin);
            await w.Source("covered", "main", Origin, "counted-by");
            await w.Sample("under", "covered", 1, Then(11.5), 2_500, 2_400, 100, baseline: false);
            await w.Source("turned", "main", Origin);
            await w.Response("anchor", "m", "turned", "t-turned", Then(13), Then(13), (4_000, 0, 0, 0, 0), "gpt-6.2-sol", null, "gpt-6.2-sol", null, Then(13), "main");
            await w.Pair("anchor", "turned", Then(12.9), 5);
            await w.Sample("before", "turned", 6, Then(12.8), 4_000, 4_000, 0, baseline: false);
            await w.Context("t-next", "turned", "gpt-6.2-sol", Then(12.7), 7);
            await w.Sample("after", "turned", 7, Then(12.6), 7_000, 3_000, 0, baseline: false);
            await w.Sample("after-2", "turned", 8, Then(12.5), 9_000, 2_000, 0, baseline: false);
        });
        Check(ledger.Service.Kept.Windows == 2, $"Two finished windows, kept {ledger.Service.Kept}.");
        DateTimeOffset Ago(double hours) => ledger.Now.AddHours(-hours);
        Task Expect(string name, string? reason, Func<Writer, Task>? change, bool matters = true) => ledger.Expect(name, reason, change, matters);

        // More rows than allowed are not kept at all.
        var small = new QuotaForecastV2Service(ledger.Db) { MostRows = ledger.Service.Kept.Rows - 1 };
        await AskAsync(small, start);
        Check(small.Kept.Rows == 0, $"{small.MostRows} rows are allowed, kept {small.Kept}.");

        await Expect("nothing new", null, null);
        await Expect("one response and one reading", null, w => ledger.Work(w, ledger.Now, 12, reset, "third"));
        await Expect("archived copy of a session", null, w => w.Source("third", "main", Origin, "archive/third"), matters: false);
        await Expect("late reading", "rows", w => w.Observation(ledger.Reading(Ago(3), 14, reset, "third")));
        await Expect("late response", "rows", w => ledger.Response(w, "late", Ago(3.2), "third", "t-third"));
        await Expect("late pair", "rows", w => w.Pair("unpaired", "third", Then(5).AddSeconds(2), 77));
        await Expect("late turn context", "rows", w => w.Context("t-late", "third", "gpt-6.3-astra", ledger.Now, 3));
        await Expect("late turn context of a copy", "rows", w => w.Context("t-copied", "copied", "gpt-6.3-astra", ledger.Now, 4));
        await Expect("late legacy reading", "rows", async w =>
        {
            // Its admission has a case of its own.
            await w.LegacyReading("late", "third", Ago(3.4), 6, 10080, reset);
            await w.Sql("DELETE FROM quota_sample_admissions WHERE event_key='late'");
        });
        await Expect("decided admission", "rows", w => w.Decide("undecided", "accepted", new string('a', 64), "verified", true, ledger.Now));
        await Expect("admission added later", "rows", w => w.Sql("""
            INSERT INTO quota_sample_admissions (event_key,admission_state,reason_code,break_before,created_at)
            VALUES ('unadmitted','rejected','legacy_pre_v12',0,$0)
            """, Text(ledger.Now)));
        await Expect("legacy reading of an older version", "rows", w => w.Sql("UPDATE quota_samples SET quality_epoch=1 WHERE event_key='older'"));
        await Expect("closed gap", "rows", w => w.Sql("UPDATE token_samples SET is_baseline=0 WHERE event_key='gap'"));
        await Expect("late gap", "rows", w => w.Sample("gap-2", "third", 901, Ago(4), 5_000, 0, 0, baseline: true));
        await Expect("late counter", "rows", w => w.Sample("lone-late", "counted", 9, Then(9), 9_000, 800, 100, baseline: false));
        await Expect("counter of an older version", "rows", w => w.Sql("UPDATE token_samples SET quality_epoch=1 WHERE event_key='lone-older'"));
        var poll = CodexRateLimitObservationExtractor.CreateAccountLink("observation", new string('E', 32), null, B,
            CodexRateLimitAccountEvidence.AppServerAccountHash, null, ledger.Now, ledger.Now);
        await Expect("account of an old poll", "links", w => w.Link(poll));
        await Expect("withdrawn account of an old poll", "links", w => w.Link(Case.Withdraw(poll, ledger.Now)));
        await Expect("account of a new page", null, async w =>
        {
            await w.Observation(ledger.Reading(ledger.Now, 13, reset, "fourth"));
            await w.Link(ledger.Page("fourth", A, ledger.Now));
        });
        var wrong = ledger.Page("third", B, ledger.Now);
        await Expect("second account of an old page", "links", w => w.Link(wrong));
        await Expect("withdrawn account", "links", w => w.Link(Case.Withdraw(wrong, ledger.Now)));
        // The smaller content counts, and the two stand on both sides of every cut for half an hour.
        await ledger.Expect("other content of an old response", "rows", w =>
            ledger.Response(w, "late", ledger.Now, "third", "t-third", "gpt-6.3-astra", "a", 90_000), recovers: false);
        ledger.Now = ledger.Now.AddMinutes(45);
        await AskAsync(ledger.Service, ledger.Now);
        await Expect("model of an old counter", "rows", w => w.Sql(
            "INSERT INTO codex_model_events VALUES (1,'counted',$0,'gpt-6.3-astra','')", Text(Then(11))));
        await Expect("kind of an old session", "rows", w => w.Sql("UPDATE sessions SET session_kind='main' WHERE session_id='counted'"));
        // The turn between the new one and the later counter has no counter of its own before it.
        await Expect("late turn between counters", "rows", w => w.Context("t-between", "turned", "gpt-6.2-sol", Then(12.55), 1));
        await Expect("response of a turn with counters only", "rows", w => ledger.Response(w, "turned", ledger.Now, "turned", "t-next"));
        await Expect("later start of the responses", "rows", w => w.Source("turned", "main", ledger.Now));
        await Expect("file of another session", "rows", w => w.Sql(
            "UPDATE codex_response_ledger_sources SET session_id='third', updated_at=$0 WHERE source_path='counted-by'", Text(DateTimeOffset.UtcNow)));
        await Expect("file no longer listed", "rows", w => w.Sql(
            "DELETE FROM codex_response_ledger_sources WHERE source_path='archive/third'"), matters: false);
        await Expect("work in a closed window", "closed reading", w =>
            ledger.Work(w, ledger.Now.AddSeconds(-2), 26, Origin.AddDays(11), "second"));
        // It stays open until it has been quiet for two hours. A session that is behind costs one whole read, not one for each reading.
        await Expect("more work in that window", null, w =>
            ledger.Work(w, ledger.Now.AddSeconds(-2), 27, Origin.AddDays(11), "second"));
        // A reading that takes half an hour to arrive, long before the next steps.
        ledger.Now = ledger.Now.AddHours(1.5);
        var slow = ledger.Now;
        await ledger.Writer.WriteAsync([new(slow, async w =>
        {
            await ledger.Response(w, "slow", slow, "third", "t-third");
            await w.Pair("slow", "third", slow.AddSeconds(1), 79);
            await w.Observation(ledger.Reading(slow.AddSeconds(1), 13, reset, "third") with { IngestedAt = slow.AddMinutes(30) });
        })]);
        ledger.Now = ledger.Now.AddHours(1.5);
        await AskAsync(ledger.Service, ledger.Now);
        await Expect("response counted long before", "order", async w =>
        {
            await ledger.Response(w, "early", ledger.Now, "third", "t-third");
            await w.Pair("early", "third", Ago(3.5), 78);
            await w.Link(ledger.Page("fifth", A, ledger.Now));
        });
        // Another program changes the tables of an open database.
        await Expect("another schema", "rows", w => w.Sql("CREATE TABLE unrelated (x)"), matters: false);
        // The newest rows are gone and as many others stand in their place.
        await Expect("rows written again", "rows", w => w.Sql("""
            UPDATE codex_rate_limit_observations SET _ingested_ms=_ingested_ms-1
            WHERE rowid=(SELECT MAX(rowid) FROM codex_rate_limit_observations)
            """), matters: false);

        // The same numbers of rows in another file, with another reading.
        var backup = ledger.Path + ".backup";
        await ledger.MoveAsync(ledger.Path, backup, move: false);
        await using (var other = new SqliteConnection($"Data Source={backup};Pooling=False"))
        {
            await other.OpenAsync();
            using var change = other.CreateCommand();
            change.CommandText = """
                UPDATE codex_rate_limit_observations SET primary_used_percent=primary_used_percent+7
                WHERE rowid=(SELECT MAX(rowid) FROM codex_rate_limit_observations WHERE _observed_ms < $before)
                """;
            change.Parameters.AddWithValue("$before", ledger.Now.AddHours(-1.5).ToUnixTimeMilliseconds());
            Check(await change.ExecuteNonQueryAsync() == 1, "The backup has no such reading.");
        }
        await ledger.MoveAsync(backup, ledger.Path, move: true);
        await Expect("replaced database", "rows", null);
        // The slow reading has not arrived yet.
        ledger.Now = slow.AddMinutes(8);
        await Expect("clock set back", "clock", null);
    }

    // Which accounts the ledger names decides about every row of it.
    private static async Task AccountsAsync(string root)
    {
        var reset = Origin.AddDays(12);
        async Task Setup(Case c, Writer w)
        {
            await w.Session("only", "main", Origin);
            await w.Source("only", "main", Origin);
            for (var hour = 140; hour < 239; hour++) await c.Work(w, Origin.AddHours(hour), (hour - 140) / 5, reset, "only");
        }
        // No native reading names an account; two legacy ones do.
        await using (var ledger = await Case.OpenAsync(root, "unnamed", async (c, w) =>
        {
            await Setup(c, w);
            await w.LegacyReading("mine", "only", c.Now.AddHours(-5.5), 3, 10080, reset);
            await w.Decide("mine", "accepted", new string('a', 64), "verified", false, c.Now.AddHours(-5));
        }))
        {
            await ledger.Expect("one more reading", null, w => ledger.Work(w, ledger.Now, 21, reset, "only"));
            await ledger.Expect("second legacy account", "accounts", async w =>
            {
                await w.LegacyReading("other", "only", ledger.Now, 22, 10080, reset);
                await w.Decide("other", "accepted", new string('b', 64), "verified", false, ledger.Now);
            });
            await ledger.Expect("first named account", "accounts", async w =>
            {
                await w.Observation(ledger.Reading(ledger.Now, 22, reset, "named"));
                await w.Link(ledger.Page("named", A, ledger.Now));
            });
        }
        await using (var ledger = await Case.OpenAsync(root, "named", async (c, w) =>
        {
            await Setup(c, w);
            await w.Link(c.Page("only", A, Origin));
            await w.LegacyReading("mine", "only", c.Now.AddHours(-5.5), 3, 10080, reset);
            await w.Decide("mine", "accepted", new string('a', 64), "verified", false, c.Now.AddHours(-5));
        }))
        {
            await ledger.Expect("second account in the legacy rows", "accounts", async w =>
            {
                await w.LegacyReading("other", "only", ledger.Now, 22, 10080, reset);
                await w.Decide("other", "accepted", new string('b', 64), "verified", false, ledger.Now);
            });
            await ledger.Expect("another account", "accounts", async w =>
            {
                await w.Observation(ledger.Reading(ledger.Now, 2, Origin.AddDays(17), "theirs"));
                await w.Link(ledger.Page("theirs", B, ledger.Now));
            });
            await ledger.Expect("the first account again", "scope", w => ledger.Work(w, ledger.Now.AddSeconds(-2), 23, reset, "only"));
        }
        // The first answer comes before the account of the newest poll is known. The note about it goes when it is. What its
        // rounds of more than two weeks ago say about a model is in the whole ledger only, so that is read once more.
        CodexRateLimitObservation newest = null!;
        await using (var ledger = await Case.OpenAsync(root, "waiting", async (c, w) =>
        {
            await Setup(c, w);
            await w.Link(c.Page("only", A, Origin));
            await w.Observation(newest = c.Reading(c.Now.AddMinutes(-5), 20, reset, null));
        }))
            await ledger.Expect("the account of the newest poll", "rounds", w => w.Link(CodexRateLimitObservationExtractor.CreateAccountLink(
                "observation", newest.SourceEventKey, null, A, CodexRateLimitAccountEvidence.AppServerAccountHash, null, ledger.Now, ledger.Now)));
        // A ledger from before the native readings.
        await using (var ledger = await Case.OpenAsync(root, "legacy", async (c, w) =>
        {
            await w.Session("only", "main", Origin);
            for (var hour = 200; hour < 239; hour++)
                await w.LegacyReading("legacy-" + hour, "only", Origin.AddHours(hour), (hour - 190) / 5, 10080, reset);
        }))
            await ledger.Expect("first native reading", "accounts", w => w.Observation(ledger.Reading(ledger.Now, 12, reset, "only")));
    }

    private static async Task WindowsAsync(string root)
    {
        // A window that cannot be closed costs the next refresh its start, never this result.
        var cycle = new QuotaForecastV2Service.ForecastCycle
        {
            Closed = new() { From = Origin, Cut = Origin, Tolerance = default, Scope = null, Accounts = [], Anonymous = false, Gaps = [], Lines = [] }
        };
        cycle.Finish(() => null);
        Check(cycle.Next == cycle.Closed, "The finished windows are not handed on.");
        cycle.Finish(() => throw new InvalidOperationException("The window cannot be closed."));
        Check(cycle.Next is null && cycle.Failed is "InvalidOperationException", $"Finished windows are handed on although closing failed ({cycle.Failed}).");
        // One limit has ended and began before the other one, which ends within the hour.
        var reset = Origin.AddDays(10).AddMinutes(50);
        await using (var ledger = await Case.OpenAsync(root, "ended", async (c, w) =>
        {
            await w.Session("only", "main", Origin);
            await w.Source("only", "main", Origin);
            await w.Link(c.Page("only", A, Origin));
            for (var hour = 60; hour < 80; hour++)
                await w.Observation(c.Reading(Origin.AddHours(hour).AddMinutes(9), hour - 60, Origin.AddDays(9), "only", "base_model_inference"));
            for (var hour = 180; hour < 240; hour++) await c.Work(w, Origin.AddHours(hour), (hour - 180) / 3, reset, "only");
        }))
        {
            Check(ledger.Service.Kept.Windows == 1, $"One finished window, kept {ledger.Service.Kept}.");
            await ledger.Expect("one more reading", null, w => ledger.Work(w, ledger.Now, 20, reset, "only"));
            // Readings of one window can differ by that much in their reset.
            Environment.SetEnvironmentVariable(Tolerance, "240");
            try
            {
                await ledger.Expect("another tolerance", "tolerance", null);
            }
            finally
            {
                Environment.SetEnvironmentVariable(Tolerance, null);
            }
            await ledger.Expect("the usual tolerance", "tolerance", null);
            ledger.Now = reset.AddMinutes(1);
            await ledger.Expect("no window is running", "ended series", null, recovers: false);
        }
        // A round went on after a shorter one had interrupted it. It is taken apart only as long as no later one has begun.
        await using (var ledger = await Case.OpenAsync(root, "resumed", async (c, w) =>
        {
            await w.Session("only", "main", Origin);
            await w.Source("only", "main", Origin);
            await w.Link(c.Page("only", A, Origin));
            for (var hour = 50; hour < 70; hour++)
                await w.Observation(c.Reading(Origin.AddHours(hour).AddMinutes(9), hour - 50,
                    hour is >= 56 and < 61 ? Origin.AddHours(62) : Origin.AddDays(9), "only", "base_model_inference"));
            for (var hour = 180; hour < 240; hour++) await c.Work(w, Origin.AddHours(hour), (hour - 180) / 3, reset, "only");
        }))
        {
            Check(ledger.Service.Kept.Windows == 3, $"Two rounds in three parts, kept {ledger.Service.Kept}.");
            await ledger.Expect("a round after one that was resumed", "window order", w =>
                w.Observation(ledger.Reading(ledger.Now, 2, Origin.AddDays(17), "only", "base_model_inference")));
        }
        // The round began ten hours ago. The day before that belongs to every window of the limit, also to a new one.
        await using (var ledger = await Case.OpenAsync(root, "second", async (c, w) =>
        {
            await w.Session("only", "main", Origin);
            await w.Source("only", "main", Origin);
            await w.Link(c.Page("only", A, Origin));
            for (var hour = 180; hour < 230; hour++) await c.Work(w, Origin.AddHours(hour), (hour - 180) / 3, Origin.AddDays(12), "only");
            for (var hour = 230; hour < 240; hour++) await c.Work(w, Origin.AddHours(hour), hour - 230, Origin.AddDays(16), "only");
        }))
        {
            Check(ledger.Service.Kept.Windows == 1, $"One finished round, kept {ledger.Service.Kept}.");
            await ledger.Expect("first reading of a second window", "new series", w =>
                w.Observation(ledger.Reading(ledger.Now, 10, Origin.AddDays(16), "only") with
                {
                    SecondaryUsedPercent = 5, SecondaryWindowMinutes = 300, SecondaryResetsAtUnix = ledger.Now.AddHours(3).ToUnixTimeSeconds()
                }));
        }
        // A short round lay across the start of the long one that is running. It is over and closed. The next short one
        // begins ten seconds before that end: the call in between is its own now, and the closed sums must not keep it.
        await using (var ledger = await Case.OpenAsync(root, "overlap", async (c, w) =>
        {
            await w.Session("only", "main", Origin);
            await w.Source("only", "main", Origin);
            await w.Link(c.Page("only", A, Origin));
            var ends = Origin.AddHours(236);
            for (var hour = 180; hour < 240; hour++)
            {
                var (used, week) = hour < 234 ? ((hour - 180) / 3, Origin.AddHours(234)) : (hour - 234, Origin.AddHours(402));
                if (hour == 236) await c.Work(w, ends.AddSeconds(-5), used, week, "only");
                await c.Work(w, Origin.AddHours(hour).AddMinutes(20), used, week, "only");
                if (hour is >= 231 and < 236)
                    await w.Observation(c.Reading(Origin.AddHours(hour).AddMinutes(25), used, week, "only") with
                    {
                        SecondaryUsedPercent = (hour - 230) * 6, SecondaryWindowMinutes = 300, SecondaryResetsAtUnix = ends.ToUnixTimeSeconds()
                    });
            }
        }))
        {
            Check(ledger.Service.Kept.Windows == 2, $"One finished round of each length, kept {ledger.Service.Kept}.");
            await ledger.Expect("a round that begins before the end of a closed one", "closed call", w =>
                w.Observation(ledger.Reading(ledger.Now, 6, Origin.AddHours(402), "only") with
                {
                    SecondaryUsedPercent = 9, SecondaryWindowMinutes = 300,
                    SecondaryResetsAtUnix = Origin.AddHours(241).AddSeconds(-10).ToUnixTimeSeconds()
                }));
        }
        // An anonymous copy contradicts a poll of the same instant.
        reset = Origin.AddDays(12);
        await using (var ledger = await Case.OpenAsync(root, "disputed", async (c, w) =>
        {
            await w.Session("only", "main", Origin);
            await w.Source("only", "main", Origin);
            for (var hour = 140; hour < 239; hour++) await c.Work(w, Origin.AddHours(hour), (hour - 140) / 5, reset, "only");
        }))
            await ledger.Expect("anonymous copy of a poll", "anonymous conflict", async w =>
            {
                await w.Observation(ledger.Reading(ledger.Now, 22, reset, null));
                await w.LegacyReading("anonymous", null, ledger.Now, 18, 10080, reset, source: QuotaSources.CodexLocalJsonl);
            }, recovers: false);
    }

    private const string Tolerance = "TOKENSCOPE_QUOTA_RESET_TOLERANCE_SECONDS";

    // Rows that are in the file before their own clock has come, or that lie on both sides of a cut.
    private static async Task ClocksAsync(string root)
    {
        var reset = Origin.AddDays(12);
        async Task Setup(Case c, Writer w)
        {
            await w.Session("only", "main", Origin);
            await w.Source("only", "main", Origin);
            await w.Link(c.Page("only", A, Origin));
            for (var hour = 140; hour < 239; hour++) await c.Work(w, Origin.AddHours(hour), (hour - 140) / 5, reset, "only");
        }
        var start = Origin.AddDays(10);
        await using (var ledger = await Case.OpenAsync(root, "clocks", async (c, w) =>
        {
            await Setup(c, w);
            // Issued before the first cut, counted after it. Only its reading tells that another limit paid for it.
            await c.Response(w, "long", start.AddMinutes(-45), "only", "t-only");
            await w.Pair("long", "only", start.AddMinutes(-20), 500);
            await w.Observation(c.Reading(start.AddHours(-5), 1, reset, "only", "base_model_inference"));
            await c.Response(w, "unnamed", start.AddHours(-4), "only", "t-ahead", model: null);
            await w.LegacyReading("undecided", null, start.AddHours(-3.6), 19, 10080, reset);
            await w.Sample("lone", "later", 1, start.AddHours(-4.5), 2_000, 1_900, 100, baseline: false);
        }))
        {
            Task Expect(string name, string? reason, Func<Writer, Task>? change, bool recovers = true) =>
                ledger.Expect(name, reason, change, matters: false, recovers);
            await ledger.Expect("reading of a long response", null, w =>
                w.Observation(ledger.Reading(start.AddMinutes(-20), 2, reset, "only", "base_model_inference")));
            await Expect("late reading ahead of the clock", "rows", w => w.Observation(
                ledger.Reading(start.AddHours(-3), 17, reset, "only") with { IngestedAt = ledger.Now.AddSeconds(30) }));
            await Expect("late response ahead of the clock", "rows", w => w.Response("ahead", "m", "only", "t-only", start.AddHours(-3.1),
                ledger.Now.AddSeconds(30), (50_000, 30_000, 0, 900, 100), "gpt-6.2-sol", null, "gpt-6.2-sol", "fast", start, "main"));
            await Expect("decision ahead of the clock", "rows", w =>
                w.Decide("undecided", "accepted", new string('a', 64), "verified", true, ledger.Now.AddSeconds(30)));
            await Expect("turn context ahead of the clock", "rows", w =>
                w.Context("t-ahead", "only", "gpt-6.3-astra", ledger.Now.AddMinutes(30), 3), recovers: false);
            ledger.Now = ledger.Now.AddMinutes(31);
            await Expect("the clock reaches the context", "first", null);
            await Expect("session ahead of the clock", "rows", w => w.Session("later", "subagent", ledger.Now.AddMinutes(30)), recovers: false);
            ledger.Now = ledger.Now.AddMinutes(31);
            await Expect("the clock reaches the session", "first", null);
            ledger.Now = ledger.Now.AddHours(20);
            await ledger.Expect("the next morning", null, async w =>
            {
                for (var hour = 15; hour > 0; hour--) await ledger.Work(w, ledger.Now.AddHours(-hour), 21, reset, "only");
                await w.Context("t-asked", "asked", "gpt-6.2-sol", ledger.Now.AddHours(-2), 1);
                await w.Source("opened", "main", ledger.Now.AddHours(-2));
            });
            await ledger.Expect("files that grow after the cut has passed them", null, async w =>
            {
                foreach (var session in new[] { "only", "asked", "opened" }) await ledger.Work(w, ledger.Now, 22, reset, session);
            });
            ledger.Now = ledger.Now.AddHours(49);
            await Expect("two days later", "age", null);
        }
        // The turn of a response is not known and its settings carry a later time. That time alone gives it a model.
        await using (var ledger = await Case.OpenAsync(root, "settings", async (c, w) =>
        {
            await Setup(c, w);
            await w.Response("unnamed", "m", "only", "t-missing", start.AddHours(-2), start.AddHours(-2), (50_000, 30_000, 0, 900, 100),
                null, null, "gpt-6.2-sol", "fast", start.AddMinutes(20), "main");
        }))
        {
            await ledger.Expect("settings ahead of the clock", null, null);
            ledger.Now = start.AddMinutes(19);
            await ledger.Expect("the clock reaches the settings", null, null);
        }
        // Late rows through the program's own writer. It stamps them with the real time, which lies ahead here.
        CodexResponseLedgerTracker Rollout(string name) => new(System.IO.Path.Combine(root, "rollout-2026-12-14T00-00-00-" + name));
        var file = Rollout("aaaaaaaa-1111-4111-8111-111111111111.jsonl");
        await using (var ledger = await Case.OpenAsync(root, "writer", async (c, w) =>
        {
            await Setup(c, w);
            await c.Response(w, "waiting", start.AddHours(-4.2), file.OwnerSessionId, "t-waiting");
        }))
        {
            async Task Expect(string name, string? reason, CodexResponseLedgerTracker from, Action<CodexResponseLedgerBatch> add)
            {
                from.Stats.FirstRecordAt ??= ledger.Now;
                from.Stats.RecordsSeen++;
                from.ProcessedOffset += 100;
                var batch = new CodexResponseLedgerBatch();
                add(batch);
                await ledger.Db.ApplyCodexResponseLedgerBatchAsync(from, batch, from.ProcessedOffset, ledger.Now.UtcDateTime, true);
                await ledger.Expect(name, reason, null);
            }
            CodexResponseLedgerEntry Response(string id, string session, DateTimeOffset at) => new("openai", new string('b', 64), id,
                session, null, "t-" + id, null, at, file.SourcePath, 1, 1, new(900, 0, 0, 100, 0, 1_000), "gpt-6.2-sol", null, null, "root",
                null, null, null);
            await Expect("written response", null, file, b => b.Responses.Add(Response("timely", file.OwnerSessionId, ledger.Now)));
            await Expect("written late response", "rows", file, b =>
                b.Responses.Add(Response("belated", file.OwnerSessionId, ledger.Now.AddHours(-3))));
            await Expect("written late turn context", "rows", file, b => b.TurnContexts.Add(
                new("t-waiting", file.OwnerSessionId, "gpt-6.2-sol", null, ledger.Now.AddHours(-4), file.SourcePath, 9)));
            await Expect("written late pair", "rows", file, b => b.Pairs.Add(
                new("openai", "waiting", file.OwnerSessionId, start.AddHours(-4.1), 10, file.SourcePath)));
            // The name of a compressed file does not tell the session. A record may come before the one that does.
            void Name(CodexResponseLedgerTracker from, string owner, CodexResponseLedgerBatch b)
            {
                from.ProcessLine("{\"timestamp\":\"2026-12-14T00:00:00.000Z\",\"type\":\"session_meta\",\"payload\":{\"id\":\"" + owner + "\"}}", 0, b);
                Check(from.OwnerSessionId == owner, "The file has no session.");
            }
            const string first = "bbbbbbbb-1111-4111-8111-111111111111", second = "cccccccc-1111-4111-8111-111111111111";
            var packed = Rollout(first + ".jsonl.zst");
            await Expect("response ahead of the name of its session", "rows", packed, b =>
            {
                b.Responses.Add(Response("early", packed.OwnerSessionId, ledger.Now.AddHours(-4)));
                Name(packed, first, b);
            });
            // A known file is read again from its start, a compressed one always.
            var once = Rollout(second + ".jsonl.zst");
            await Expect("compressed file", null, once, b =>
            {
                Name(once, second, b);
                b.Responses.Add(Response("packed", second, ledger.Now));
            });
            var again = Rollout(second + ".jsonl.zst");
            // No cut passes the last late response, whose arrival lies ahead. This one is older.
            await Expect("response ahead of the name of a known file's session", "rows", again, b =>
            {
                b.Responses.Add(Response("hidden", again.OwnerSessionId, ledger.Now.AddHours(-5)));
                Name(again, second, b);
            });
        }
        // Only the proof for the next refresh reads when a file was written. No answer depends on it.
        await using (var ledger = await Case.OpenAsync(root, "unreadable", Setup))
        {
            Task Written(Writer w, string time) => w.Sql("UPDATE codex_response_ledger_sources SET updated_at=$0 WHERE source_path='only'", time);
            await ledger.Expect("file with a broken time", "error: FormatException", w => Written(w, "never"), matters: false, recovers: false);
            Check(ledger.Service.Kept.Rows == 0 && ledger.Service.NotKept is "FormatException",
                $"Nothing proves the rows that were kept: {ledger.Service.Kept} ({ledger.Service.NotKept}).");
            await ledger.Expect("file whose time is still broken", "first", null, recovers: false);
            await ledger.Expect("file with a time again", "first", w => Written(w, Text(DateTimeOffset.UtcNow)), matters: false);
        }
        // A time written with another offset does not sort where it belongs.
        await using (var ledger = await Case.OpenAsync(root, "zoned", Setup))
            await ledger.Expect("time of another zone", "order", async w =>
            {
                var at = ledger.Now.AddMinutes(-75);
                await w.LegacyReading("zoned", "only", at, 12, 10080, reset,
                    written: at.ToOffset(TimeSpan.FromHours(1)).ToString("O", CultureInfo.InvariantCulture));
            }, recovers: false);
        // Nothing orders two counters of one instant.
        await using (var ledger = await Case.OpenAsync(root, "ties", Setup))
            await ledger.Expect("two counters of one instant", "order", async w =>
            {
                foreach (var session in new[] { "left", "right" })
                    await w.Sample("lone-" + session, session, 1, ledger.Now.AddMinutes(-5), 2_000, 1_900, 100, baseline: false);
            }, recovers: false);
    }

    // A refresh looks only at what was written since the last one. That is enough as long as no statement of the
    // program changes or removes an earlier row, and as long as one single statement fills each response ledger:
    // the one that shares its transaction with the row of the rollout file.
    public static Task AppendOnlyAsync()
    {
        using var file = new PEReader(File.OpenRead(typeof(TelemetryRepository).Assembly.Location));
        var reader = file.GetMetadataReader();
        var texts = new List<string>();
        for (var handle = reader.GetNextHandle(MetadataTokens.UserStringHandle(0)); !handle.IsNil; handle = reader.GetNextHandle(handle))
            texts.Add(Regex.Replace(reader.GetUserString(handle), @"\s+", " "));
        foreach (var (table, changes, inserts) in new[]
        {
            ("codex_rate_limit_observations", false, 0), ("codex_rate_limit_account_links", false, 0),
            ("codex_response_ledger", false, 1), ("codex_response_token_pairs", false, 1), ("codex_response_turn_contexts", false, 1),
            // Open admissions, baselines and earlier epochs change in place and are compared; the files are marks themselves.
            ("quota_samples", true, 0), ("quota_sample_admissions", true, 0), ("token_samples", true, 0), ("codex_response_ledger_sources", true, 1)
        })
        {
            var insert = new Regex($@"INSERT (OR \w+ )?INTO (main\.)?{table}\b(?<rest>[^;]*)", RegexOptions.IgnoreCase);
            var remove = new Regex($@"(DELETE FROM|REPLACE INTO|DROP TABLE( IF EXISTS)?) (main\.)?{table}\b", RegexOptions.IgnoreCase);
            var change = new Regex($@"UPDATE( OR \w+)? (main\.)?{table}\b", RegexOptions.IgnoreCase);
            var count = texts.Sum(text => insert.Matches(text).Count);
            Check(inserts == 0 ? count > 0 : count == inserts, $"{count} statements write {table}.");
            var found = texts.Find(text => remove.IsMatch(text) || insert.Matches(text).Any(m => m.Value.Contains("OR REPLACE", StringComparison.OrdinalIgnoreCase))
                || !changes && (change.IsMatch(text) || insert.Matches(text).Any(m =>
                    m.Groups["rest"].Value.Contains("DO UPDATE", StringComparison.OrdinalIgnoreCase))));
            Check(found is null, $"Rows of {table} no longer stay as they were written. A refresh must then compare them: {found}");
            if (table == "codex_response_ledger_sources")
                Check(texts.Where(text => insert.IsMatch(text) || change.IsMatch(text)).All(text => text.Contains("updated_at = $now")),
                    "A rollout file can be written without a new time. A refresh would not look at its sessions.");
        }
        // A build that stores the position of a file later than its rows leaves rows behind that no refresh looks for until
        // then. It has to add the sessions of the waiting positions to those of the files that were written.
        Check(typeof(TelemetryRepository).GetProperty("SourceProgressDelay") is null,
            "The position of a rollout file can now be stored after its rows. A refresh would not look at its session in time.");
        Console.WriteLine("PASS kept forecast: the program adds to its ledgers and never takes back or rewrites a row that is not compared.");
        return Task.CompletedTask;
    }

    private static TimeSpan Pause(Random random) => random.Next(100) switch
    {
        < 62 => TimeSpan.FromSeconds(random.Next(20, 200)),
        < 90 => TimeSpan.FromMinutes(random.Next(4, 45)),
        < 98 => TimeSpan.FromMinutes(random.Next(60, 240)),
        _ => TimeSpan.FromMinutes(random.Next(480, 900))
    };

    private sealed record Event(DateTimeOffset Arrival, Func<Writer, Task> Write);

    // Codex work of two weeks and more, with everything the ledger records about it.
    private sealed class History
    {
        private readonly Random _random;
        private readonly bool _twoOwners, _twoPlans, _twoOrders;
        private string _plan = "pro";
        private bool _hoursFirst;
        private readonly List<Session> _sessions = [];
        private int _number;
        public List<Event> Events { get; } = [];

        private sealed record Session(string Id, string Page, string Owner, string Kind, bool Ledger)
        {
            public long Ordinal { get; set; }
            public long Total { get; set; }
            public string Turn { get; set; } = "";
            public DateTimeOffset TurnAt { get; set; }
        }

        private sealed class Meter(string limit, int minutes)
        {
            public string Limit => limit;
            public int Minutes => minutes;
            public DateTimeOffset Reset;
            public double Used;
        }

        public History(Random random, int seed)
        {
            _random = random;
            _twoOwners = seed % 4 == 3;
            _twoPlans = seed % 5 == 2;
            _twoOrders = seed % 5 == 4;
            var week = new Meter("codex", 10080);
            var hours = new Meter("codex", 300);
            var other = new Meter("base_model_inference", seed % 2 == 0 ? 300 : 10080);
            var owner = A;
            for (var at = Origin; at < Origin.AddDays(16); at += Gap())
            {
                if (_twoOwners && Chance(2)) owner = owner == A ? B : A;
                if (_twoPlans && Chance(1)) _plan = _plan == "pro" ? "plus" : "pro";
                // The short limit moves to the first slot, and back.
                if (_twoOrders && Chance(1)) _hoursFirst = !_hoursFirst;
                var (first, second) = _hoursFirst ? (hours, week) : (week, hours);
                // Resets come on time, early, or after an idle week.
                if (at >= week.Reset || Chance(1) && Chance(60)) Begin(week, at, Chance(20) ? 1 : 0);
                if (at >= hours.Reset) Begin(hours, at, 0);
                if (_sessions.Count == 0 || Chance(8)) _sessions.Add(Open(at, owner));
                // An old session can speak again after days.
                var session = Chance(4) ? _sessions[random.Next(_sessions.Count)] : _sessions[^1];
                if (at < Origin.AddDays(4) && Chance(25))
                {
                    if (at >= other.Reset) Begin(other, at, 0);
                    other.Used = Math.Min(100, other.Used + random.Next(3));
                    Poll(at, other, null, owner);
                    Response(at, session, other, null);
                    continue;
                }
                week.Used = Math.Min(100, week.Used + (Chance(35) ? random.Next(1, 4) : 0));
                hours.Used = Math.Min(100, hours.Used + random.Next(3));
                if (session.Ledger) Response(at, session, first, Chance(80) ? second : null);
                else Uncovered(at, session);
                if (Chance(30)) Poll(at.AddSeconds(random.Next(5, 50)), first, second, owner);
                if (Chance(3)) Baseline(at.AddSeconds(3), session);
                if (Chance(2)) CounterOnly(at.AddSeconds(5), session);
            }
        }

        private bool Chance(int percent) => _random.Next(100) < percent;
        private string Digest() => Convert.ToHexString(Bytes(16));
        private byte[] Bytes(int count)
        {
            var bytes = new byte[count];
            _random.NextBytes(bytes);
            return bytes;
        }
        private TimeSpan Gap() => Chance(6) ? TimeSpan.FromMinutes(_random.Next(60, 500))
            : TimeSpan.FromMilliseconds(_random.Next(20_000, 900_000));
        private void Begin(Meter meter, DateTimeOffset at, double used)
        {
            meter.Reset = DateTimeOffset.FromUnixTimeSeconds(at.AddMinutes(meter.Minutes).ToUnixTimeSeconds() - _random.Next(90));
            meter.Used = used;
        }

        // Most rows arrive at once, some after minutes, few after hours or days.
        private DateTimeOffset Later(DateTimeOffset at, int late = 3) => _random.Next(100) switch
        {
            var n when n < late => at.AddMinutes(_random.Next(40, 2_000)),
            var n when n < late + 12 => at.AddSeconds(_random.Next(60, 1_500)),
            _ => at.AddMilliseconds(_random.Next(200, 3_000))
        };

        private void Add(DateTimeOffset arrival, Func<Writer, Task> write) => Events.Add(new(arrival, write));

        private Session Open(DateTimeOffset at, string owner)
        {
            var session = new Session($"thread-{++_number:0000}-{Digest()[..6]}", Chance(20) ? "p1" : "", owner,
                Chance(25) ? "subagent" : "main", Ledger: !Chance(5));
            var arrival = Later(at, 6);
            Add(arrival, w => w.Session(session.Id, session.Kind, at));
            if (Chance(92))
            {
                var link = Link("thread_page", session.Id + "|" + session.Page, owner,
                    CodexRateLimitAccountEvidence.RolloutCreatorAccountHash, at, arrival, Chance(5) ? 3 : null);
                Correct(link, arrival, owner);
            }
            return session;
        }

        // A second account for the same scope, and sometimes its withdrawal.
        private void Correct(CodexRateLimitAccountLink link, DateTimeOffset at, string owner)
        {
            if (!Chance(3)) return;
            var wrong = Link(link.ScopeKind, link.ScopeRef, owner == A ? B : A, link.EvidenceType, at, Later(at.AddMinutes(_random.Next(300)), 20), null);
            if (!Chance(60)) return;
            var when = wrong.RecordedAt.AddMinutes(_random.Next(400));
            var withdrawal = CodexRateLimitObservationExtractor.CreateAccountLink(link.ScopeKind, link.ScopeRef, null,
                wrong.AccountScopeHash, link.EvidenceType, null, when, when, CodexRateLimitAccountEvidence.Revokes, wrong.LinkKey);
            Add(when, w => w.Link(withdrawal));
        }

        private CodexRateLimitAccountLink Link(string kind, string scope, string owner, string evidence, DateTimeOffset at,
            DateTimeOffset recorded, long? from)
        {
            var link = CodexRateLimitObservationExtractor.CreateAccountLink(kind, scope, from, owner, evidence, null, at, recorded);
            Add(recorded, w => w.Link(link));
            return link;
        }

        private void Poll(DateTimeOffset at, Meter first, Meter? second, string owner)
        {
            var row = Reading(at, first, second, null, null, 0, Later(at));
            Add(row.IngestedAt, w => w.Observation(row));
            if (!Chance(94)) return;
            var link = Link("observation", row.SourceEventKey, owner, CodexRateLimitAccountEvidence.AppServerAccountHash, at,
                Chance(3) ? Later(row.IngestedAt, 60) : row.IngestedAt, null);
            Correct(link, row.IngestedAt, owner);
        }

        private CodexRateLimitObservation Reading(DateTimeOffset at, Meter first, Meter? second, string? thread, string? page,
            long ordinal, DateTimeOffset arrival)
        {
            var balance = first.Used >= 100 ? 50_000 - _number : 50_000;
            // Some snapshots lack the reset of a slot.
            long? Reset(Meter meter) => Chance(1) ? null : meter.Reset.ToUnixTimeSeconds() + _random.Next(2);
            return new()
            {
                SourceEventKey = Digest(), EquivalenceKey = Digest(),
                Source = thread is null ? CodexRateLimitObservationSources.CodexAppServer : CodexRateLimitObservationSources.CodexJsonl,
                ThreadId = thread, OriginThreadId = thread, PageId = page is { Length: > 0 } ? page : null, EventOrdinal = ordinal,
                ObservedAt = at, ObservedAtRaw = at.UtcDateTime.ToString("O"), IngestedAt = arrival,
                FetchedAt = thread is null ? at.AddMilliseconds(_random.Next(500)) : null,
                LimitId = first.Limit, PlanType = Chance(3) ? null : _plan,
                PrimaryUsedPercent = first.Used, PrimaryWindowMinutes = first.Minutes, PrimaryResetsAtUnix = Reset(first),
                SecondaryUsedPercent = second?.Used, SecondaryWindowMinutes = second?.Minutes,
                SecondaryResetsAtUnix = second is null ? null : Reset(second),
                CreditsBalanceText = balance.ToString(CultureInfo.InvariantCulture), CreditsBalanceE10 = balance * 10_000_000_000L,
                CreditsHasCredits = true, CreditsUnlimited = false
            };
        }

        private void Turn(Session session, DateTimeOffset at)
        {
            session.Turn = $"turn-{++_number}";
            session.TurnAt = at.AddMilliseconds(-_random.Next(500, 9_000));
            session.Ordinal++;
            // The context can reach the ledger long after the responses that need it.
            if (Chance(90)) Context(session, Later(at, 8));
        }

        private void Context(Session session, DateTimeOffset arrival)
        {
            var (turn, at, ordinal) = (session.Turn, session.TurnAt, session.Ordinal);
            var model = Chance(70) ? "gpt-6.2-sol" : "gpt-6.3-astra";
            Add(arrival, w => w.Context(turn, session.Id, model, at, ordinal));
        }

        private void Response(DateTimeOffset time, Session session, Meter first, Meter? second)
        {
            var at = time.AddTicks(_random.Next(10_000_000));
            if (session.Turn.Length == 0 || Chance(30)) Turn(session, at);
            var number = ++_number;
            var id = $"resp-{number * 7919 % 100_003:000000}-{number}";
            var arrival = Later(at);
            if (session.Total == 0)
                Add(Chance(4) ? Later(arrival, 70) : arrival, w => w.Source(session.Id, session.Kind, at));
            var input = _random.Next(2_000, 180_000);
            var output = _random.Next(20, 4_000);
            var tokens = (Cached: _random.Next(input), Write: _random.Next(3) * 7, Reasoning: _random.Next(output));
            string? record = Chance(70) ? Chance(6) ? "claude/other" : Chance(60) ? "gpt-6.2-sol" : "gpt-6.3-astra" : null;
            string? context = record is null && Chance(40) ? "gpt-6.2-sol" : null;
            string? tier = Chance(60) ? "fast" : Chance(50) ? "standard" : null;
            var settings = Chance(2) ? at.AddHours(2) : session.TurnAt;
            var turn = session.Turn;
            // Few rows were stored while the clock was ahead.
            DateTimeOffset Stamped(DateTimeOffset when) => _random.Next(400) == 0 ? when.AddMinutes(_random.Next(200)) : when;
            void Row(string fingerprint, DateTimeOffset observed, DateTimeOffset when, int size)
            {
                var stored = Stamped(when);
                Add(when, w => w.Response(id, fingerprint, session.Id, turn, observed, stored,
                    (input + size, tokens.Cached, tokens.Write, output, tokens.Reasoning),
                    record, context, record ?? context ?? "gpt-6.2-sol", tier, settings, session.Kind));
            }
            Row("m" + Digest(), at, arrival, 0);
            // A second content for one id. The smaller fingerprint counts.
            if (Chance(2)) Row((Chance(50) ? "a" : "z") + Digest(), Chance(50) ? at : at.AddMinutes(_random.Next(200)), Later(arrival, 40), 5);

            session.Ordinal++;
            session.Total += input + output;
            var counted = DateTimeOffset.FromUnixTimeMilliseconds(at.ToUnixTimeMilliseconds() + _random.Next(40, 2_500));
            // Few counts are far from their response, or even before it.
            if (Chance(3)) counted = counted.AddMinutes(Chance(50) ? _random.Next(20, 120) : -_random.Next(1, 3)).AddMilliseconds(-900);
            var ordinal = session.Ordinal;
            var counter = session.Id;
            // Another rollout holds a copy, in a turn of its own. Either copy counts, and either can have the count.
            // A file that says nothing about that time leaves the sample beside the count uncovered.
            if (Chance(3))
            {
                var copy = new Session($"copy-{++_number:0000}-{Digest()[..6]}", "", session.Owner, "fork", Ledger: true)
                {
                    Turn = $"turn-{++_number}", TurnAt = Chance(50) ? at.AddSeconds(-2) : at.AddMinutes(_random.Next(300)), Ordinal = 1
                };
                var (when, print, ahead) = (Later(arrival, 30), (Chance(50) ? "a" : "z") + Digest(), Chance(10) ? at.AddHours(2) : at);
                var stored = Stamped(when);
                Add(when, w => w.Response(id, print, copy.Id, copy.Turn, at, stored,
                    (input, tokens.Cached, tokens.Write, output, tokens.Reasoning), null, null, "gpt-6.2-sol", tier, ahead, "fork"));
                if (Chance(60)) Context(copy, Later(copy.TurnAt > when ? copy.TurnAt : when, 40));
                var begins = Chance(50) ? at : counted.AddMinutes(5);
                if (Chance(50)) Add(when, w => w.Source(copy.Id, "fork", begins));
                if (Chance(60))
                {
                    counter = copy.Id;
                    Sample(counted, copy, (input, output), Later(counted, 10), baseline: false);
                }
            }
            if (Chance(94))
                Add(Chance(3) ? Later(arrival, 70) : arrival, w => w.Pair(id, counter, counted, ordinal));
            if (Chance(95))
            {
                var row = Reading(counted, first, second, session.Id, session.Page, ordinal, Later(counted));
                Add(row.IngestedAt, w => w.Observation(row));
                // The same event in a copied rollout, under another key.
                if (Chance(5))
                {
                    var copy = row with
                    {
                        SourceEventKey = Digest(), IngestedAt = Later(counted, 30), ThreadId = Chance(50) ? row.ThreadId : row.ThreadId + "-copy"
                    };
                    Add(copy.IngestedAt, w => w.Observation(copy));
                }
            }
            if (Chance(25)) LegacyReading(counted, session, first, Later(counted));
            if (Chance(50)) Sample(counted, session, (input, output), Later(counted), baseline: false);
        }

        private void LegacyReading(DateTimeOffset at, Session session, Meter meter, DateTimeOffset arrival)
        {
            var key = "legacy-" + ++_number;
            var poll = Chance(30);
            var used = Chance(4) ? Math.Max(0, meter.Used - 1) : meter.Used;
            var (minutes, reset, plan) = (meter.Minutes, meter.Reset, _plan);
            Add(arrival, w => w.LegacyReading(key, poll ? null : session.Id, at, used, minutes, reset, plan));
            // An admission is decided at once, much later, or never.
            if (!Chance(poll ? 95 : 50)) return;
            var decided = Later(arrival.AddMilliseconds(1), 10);
            var state = Chance(90) ? "accepted" : "rejected";
            var hash = (_twoOwners && Chance(40) ? "b" : "a").PadRight(64, '0');
            var (reason, stop) = (Chance(5) ? "confirmed_reset_candidate" : "verified", Chance(4));
            Add(decided, w => w.Decide(key, state, hash, reason, stop, decided));
        }

        private void Sample(DateTimeOffset at, Session session, (int Input, int Output) delta, DateTimeOffset arrival, bool baseline)
        {
            var number = ++_number;
            var ordinal = session.Ordinal;
            var total = session.Total;
            Add(arrival, w => w.Sample("sample-" + number, session.Id, ordinal, at, total, delta.Input, delta.Output, baseline));
            if (!baseline || !Chance(60)) return;
            // The replayed history can close the gap in place.
            Add(Later(arrival, 40), w => w.Sql("UPDATE token_samples SET is_baseline=0 WHERE event_key=$0", "sample-" + number));
        }

        private void Baseline(DateTimeOffset at, Session session) => Sample(at, session, (0, 0), Later(at), baseline: true);

        // A session known only from counters, with its own model evidence.
        private void Uncovered(DateTimeOffset at, Session session)
        {
            session.Ordinal++;
            session.Total += 1_000;
            Sample(at.AddTicks(_random.Next(9_999)), session, (900, 100), Later(at), baseline: false);
            if (!Chance(40)) return;
            var (when, arrival, model) = (Text(at.AddSeconds(-1)), Later(at, 12), Chance(60) ? "gpt-6.2-sol" : "gpt-6.1-sol");
            Add(arrival, w => w.Sql("INSERT OR IGNORE INTO codex_model_events VALUES (1,$0,$1,$2,$3)",
                session.Id, when, model, Chance(50) ? "fast" : ""));
            if (Chance(20))
                Add(Later(arrival, 50), w => w.Sql("""
                    UPDATE codex_model_events SET service_tier='conflicting' WHERE session_id=$0 AND observed_at=$1
                    """, session.Id, when));
        }

        // A new turn that logs counters only, until one of its responses turns up.
        private void CounterOnly(DateTimeOffset at, Session session)
        {
            if (!session.Ledger || session.Total == 0) return;
            session.Ordinal++;
            Sample(at, session, (0, 0), at.AddMilliseconds(300), baseline: false);
            session.Turn = $"turn-{++_number}";
            session.TurnAt = at.AddMilliseconds(100);
            session.Ordinal++;
            Context(session, at.AddMilliseconds(300));
            session.Total += 1_000;
            Sample(at.AddMilliseconds(200), session, (1_000, 0), at.AddMilliseconds(400), baseline: false);
            if (Chance(50)) session.Turn = "";
        }
    }

    private static string Text(DateTimeOffset at) => at.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    private sealed class Writer(TelemetryRepository db, string path) : IAsyncDisposable
    {
        private readonly SqliteConnection _connection = new($"Data Source={path};Pooling=False;Foreign Keys=False");
        private readonly List<CodexRateLimitObservation> _observations = [];
        private readonly List<CodexRateLimitAccountLink> _links = [];
        private SqliteTransaction? _transaction;

        public async Task WriteAsync(IEnumerable<Event> events)
        {
            if (_connection.State != System.Data.ConnectionState.Open) await _connection.OpenAsync();
            _transaction = _connection.BeginTransaction();
            foreach (var item in events) await item.Write(this);
            _transaction.Commit();
            _transaction = null;
            await db.InsertCodexRateLimitObservationsAsync([.. _observations]);
            await db.InsertCodexRateLimitAccountLinksAsync([.. _links]);
            _observations.Clear();
            _links.Clear();
        }

        public Task Observation(CodexRateLimitObservation row)
        {
            _observations.Add(row);
            return Task.CompletedTask;
        }

        public Task Link(CodexRateLimitAccountLink link)
        {
            _links.Add(link);
            return Task.CompletedTask;
        }

        public Task Session(string id, string kind, DateTimeOffset at) => Sql("""
            INSERT OR IGNORE INTO sessions (provider,session_id,source_path,started_at,last_event_at,coverage,provenance,session_kind,quality_epoch)
            VALUES ('codex',$0,$0,$1,$1,'full','LocalExact',$2,1)
            """, id, Text(at), kind);

        // A file that proves from when on the responses of a session are recorded.
        public Task Source(string session, string kind, DateTimeOffset at, string? path = null) => Sql("""
            INSERT INTO codex_response_ledger_sources VALUES
              ($3,$3,$0,$1,0,0,0,$2,0,1,0,0,0,0,0,0,0,0,0,$2,$2,$4)
            ON CONFLICT(source_path) DO UPDATE SET first_record_at=excluded.first_record_at, updated_at=excluded.updated_at
            """, session, kind, Text(at), path ?? session, Text(DateTimeOffset.UtcNow));

        // The program adds the rows of a rollout file and stamps the row of
        // that file in one transaction. This is the file that grows.
        private Task Stamp(string session) => Sql("""
            INSERT INTO codex_response_ledger_sources VALUES
              ($0 || '.jsonl',$0,$0,'main',0,0,0,$1,0,0,0,0,0,0,0,0,0,0,0,NULL,NULL,$1)
            ON CONFLICT(source_path) DO UPDATE SET updated_at=excluded.updated_at
            """, session, Text(DateTimeOffset.UtcNow));

        public async Task Context(string turn, string session, string model, DateTimeOffset at, long ordinal)
        {
            await Sql("""
                INSERT OR IGNORE INTO codex_response_turn_contexts (turn_id,session_id,model,effort,observed_at,source_path,source_ordinal)
                VALUES ($0,$1,$2,'high',$3,$1,$4)
                """, turn, session, model, Text(at), ordinal);
            await Stamp(session);
        }

        public async Task Response(string id, string fingerprint, string session, string turn, DateTimeOffset at, DateTimeOffset arrival,
            (int Input, int Cached, int Write, int Output, int Reasoning) tokens, string? record, string? context, string settingsModel,
            string? tier, DateTimeOffset settings, string kind)
        {
            await Sql("""
                INSERT OR IGNORE INTO codex_response_ledger
                  (issuer,response_id,content_fingerprint,ledger_epoch,session_id,turn_id,observed_at,source_path,source_ordinal,
                   source_line_offset,input_tokens,cached_input_tokens,cache_write_input_tokens,output_tokens,reasoning_output_tokens,
                   total_tokens,record_model,turn_context_model,settings_model,settings_service_tier,settings_observed_at,session_kind,inserted_at)
                VALUES ('openai',$0,$1,$2,$3,$4,$5,$3,1,1,$6,$7,$8,$9,$10,$11,$12,$13,$14,$15,$16,$17,$18)
                """, id, fingerprint, TelemetryRepository.CodexResponseLedgerEpoch, session, turn, Text(at), tokens.Input, tokens.Cached,
                tokens.Write, tokens.Output, tokens.Reasoning, tokens.Input + tokens.Output, record, context, settingsModel, tier,
                Text(settings), kind, Text(arrival));
            await Stamp(session);
        }

        public async Task Pair(string response, string session, DateTimeOffset at, long ordinal)
        {
            await Sql("""
                INSERT OR IGNORE INTO codex_response_token_pairs
                  (issuer,response_id,session_id,token_count_observed_at,token_count_ordinal,source_path) VALUES ('openai',$0,$1,$2,$3,$1)
                """, response, session, Text(at), ordinal);
            await Stamp(session);
        }

        // No session: a poll of the app server, unless the source says something else. A trigger adds its open admission.
        // A row is written once as it has to be. The program may forbid to change it afterwards.
        public Task LegacyReading(string key, string? session, DateTimeOffset at, double used, int minutes, DateTimeOffset reset,
            string plan = "pro", int epoch = 1, string? source = null, string? written = null) => Sql("""
            INSERT INTO quota_samples (event_key,provider,session_id,observed_at,window_name,used_percent,window_minutes,resets_at,
                plan_type,provenance,source,fetched_at,quality_epoch)
            VALUES ($0,'codex',$1,$2,'primary',$3,$4,$5,$7,'OfficialLive',$6,$8,$9)
            """, key, session, written ?? Text(at), used, minutes, Text(reset),
            source ?? (session is null ? QuotaSources.CodexAppServerV2 : QuotaSources.CodexLocalJsonl), plan,
            written is null ? Text(at) : null, epoch);

        public Task Decide(string key, string state, string hash, string reason, bool stop, DateTimeOffset at) => Sql("""
            UPDATE quota_sample_admissions SET admission_state=$1, account_scope_hash=$2, account_scope_source='account_read_email_v1',
                series_key=$2, material_fingerprint=$2, reason_code=$3, break_before=$4, decided_at=$5
            WHERE event_key=$0 AND admission_state='pending'
            """, key, state, hash, reason, stop ? 1 : 0, Text(at));

        public Task Sample(string key, string session, long ordinal, DateTimeOffset at, long total, int input, int output, bool baseline) =>
            Sql("""
            INSERT OR IGNORE INTO token_samples (event_key,raw_event_key,logical_event_key,token_ordinal,semantic_fingerprint,provider,
                session_id,observed_at,input_tokens,cached_input_tokens,cache_write_input_tokens,output_tokens,reasoning_output_tokens,
                total_tokens,delta_input_tokens,delta_cached_input_tokens,delta_cache_write_input_tokens,delta_output_tokens,
                delta_reasoning_output_tokens,delta_total_tokens,is_baseline,provenance,quality_epoch)
            VALUES ($0,$0,$0,$1,$0,'codex',$2,$3,$4,0,0,0,0,$4,$5,0,0,$6,0,$7,$8,'LocalExact',1)
            """, key, ordinal, session, Text(at), total, input, output, input + output, baseline ? 1 : 0);

        public async Task Sql(string sql, params object?[] values)
        {
            using var command = _connection.CreateCommand();
            command.Transaction = _transaction;
            command.CommandText = sql;
            for (var i = 0; i < values.Length; i++) command.Parameters.AddWithValue("$" + i, values[i] ?? DBNull.Value);
            await command.ExecuteNonQueryAsync();
        }

        public ValueTask DisposeAsync() => _connection.DisposeAsync();
    }

    private static Task<(QuotaForecastV2, OpenAiPerModelCalibration?)> WholeAsync(TelemetryRepository db, DateTimeOffset now) =>
        AskAsync(new QuotaForecastV2Service(db) { MostRows = 0 }, now);

    private static async Task<(QuotaForecastV2, OpenAiPerModelCalibration?)> AskAsync(QuotaForecastV2Service service, DateTimeOffset now)
    {
        var (snapshot, fit) = await service.GetSnapshotWithHeroAsync(now, CancellationToken.None);
        return (snapshot with { Diagnostics = snapshot.Diagnostics with { ComputeMs = 0, ReadMetersMs = 0 } }, fit);
    }

    private static void Same(object? expected, object? actual, string label)
    {
        if (Difference(expected, actual, "result", 0) is { } difference)
            throw new InvalidOperationException($"{label}: {difference}");
    }

    // Every field of the result, printed by the interface or not.
    private static string? Difference(object? expected, object? actual, string path, int depth)
    {
        if (ReferenceEquals(expected, actual)) return null;
        if (expected is null || actual is null || depth > 40) return $"{path} is {actual ?? "missing"} instead of {expected ?? "missing"}";
        if (expected is string || expected.GetType().IsPrimitive || expected is decimal or DateTimeOffset or TimeSpan or DateOnly or Enum)
            return expected is DateTimeOffset a && actual is DateTimeOffset b ? a.EqualsExact(b) ? null : $"{path} is {b:O} instead of {a:O}"
                : expected.Equals(actual) ? null : $"{path} is {actual} instead of {expected}";
        if (expected is Delegate) return null;
        if (expected is IEnumerable rows)
        {
            if (actual is not IEnumerable others) return $"{path} is no list";
            var (left, right) = (rows.Cast<object?>().ToList(), others.Cast<object?>().ToList());
            if (left.Count != right.Count) return $"{path} has {right.Count} items instead of {left.Count}";
            for (var i = 0; i < left.Count; i++)
                if (Difference(left[i], right[i], $"{path}[{i}]", depth + 1) is { } found) return found;
            return null;
        }
        if (expected.GetType() != actual.GetType()) return $"{path} is a {actual.GetType().Name} instead of a {expected.GetType().Name}";
        for (var type = expected.GetType(); type is not null && type != typeof(object); type = type.BaseType)
            foreach (var field in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                if (Difference(field.GetValue(expected), field.GetValue(actual), $"{path}.{field.Name}", depth + 1) is { } found) return found;
        return null;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
