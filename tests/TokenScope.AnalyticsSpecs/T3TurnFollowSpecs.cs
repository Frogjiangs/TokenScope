using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Hosting;
using TokenScope.Core.T3Code;

/// <summary>
/// A service that follows T3's event log must show exactly what a service that has just read the whole
/// database shows, whatever happened in between.
/// </summary>
internal static class T3TurnFollowSpecs
{
    private static readonly DateTimeOffset Clock = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
    private static readonly string[] Drivers = ["codex", "claudeAgent", "opencode", "antigravity", "gemini", "other"];
    private static readonly string[] Models = ["gpt-6.3-astra", "claude-opus-5-6", "deepseek-flash", "gemini-4-neon", "unknown"];

    public static async Task RandomHistoryAsync()
    {
        const int steps = 70;
        var (full, followed) = (0, 0);
        var histories = await RandomSeeds.RunAsync("T3 turns", 4, async seed =>
        {
            using var t3 = new FakeT3();
            var random = new Random(unchecked(seed * 7919));
            for (var n = 0; n < 6; n++) t3.NewThread(random);
            for (var n = 0; n < 30; n++) t3.StartTurn(random);
            long now = 1_000;
            var service = Service(t3, () => now);
            for (var step = 0; step < steps; step++)
            {
                for (var n = random.Next(1, 7); n > 0; n--) t3.Random(random);
                now += 15_000;
                await SameAsFreshAsync(service, t3, detail: step % 9 == 4, $"seed {seed}, step {step}, after {t3.Last}");
            }
            Interlocked.Add(ref full, service.DatabaseReads - service.FollowedReads);
            Interlocked.Add(ref followed, service.FollowedReads);
            Expect(!service.FollowDisabled, $"Seed {seed}: the half-hourly full read disagreed with the followed turns.");
        });
        // One first read per history, one more when a page first asks for requested models, the half-hourly checks, and
        // whenever a conversation is emptied that something has happened in since the last look.
        Expect(followed > histories * (steps - 8) && full <= histories * 8, $"The log was hardly used: {followed} followed, {full} full reads.");
        Console.WriteLine($"PASS T3 followed turns equal a full read ({followed} followed, {full} full)");
    }

    public static async Task UnprovableHistoryIsReadInFullAsync()
    {
        long now = 1_000;
        async Task Case(string name, Action<FakeT3, Random> change, Action<FakeT3, Random>? seen = null, bool expectFull = true)
        {
            using var t3 = new FakeT3();
            var random = new Random(41);
            for (var n = 0; n < 4; n++) t3.NewThread(random);
            for (var n = 0; n < 20; n++) t3.StartTurn(random);
            for (var n = 0; n < 40; n++) t3.Random(random);
            var service = Service(t3, () => now);
            await SameAsFreshAsync(service, t3, false, name + ", first read");
            t3.StartTurn(random);
            seen?.Invoke(t3, random);
            now += 1_000;
            await SameAsFreshAsync(service, t3, false, name + ", followed read");
            Expect(service.FollowedReads == 1 && service.DatabaseReads == 2, $"{name}: a new turn was not followed.");
            change(t3, random);
            now += expectFull ? 1_000 : 15_000;
            await SameAsFreshAsync(service, t3, false, name);
            Expect(service.DatabaseReads == 3 && service.FollowedReads == (expectFull ? 1 : 2),
                $"{name}: {service.DatabaseReads} reads, {service.FollowedReads} followed.");
            t3.StartTurn(random);
            now += 15_000;
            await SameAsFreshAsync(service, t3, false, name + ", afterwards");
            Expect(!service.FollowDisabled, name + ": following stopped.");
        }

        await Case("a compacted database renumbers its rows", (t3, _) => { t3.DropOldestTurn(); t3.Execute("VACUUM;"); });
        await Case("a migration rewrites rows without events", (t3, _) => t3.Migrate());
        await Case("an older backup is restored", (t3, _) => t3.RestoreBackup(more: 0),
            (t3, random) => { t3.TakeBackup(); for (var n = 0; n < 30; n++) t3.Random(random); });
        await Case("a restored backup has gone on to a higher position", (t3, _) => t3.RestoreBackup(more: 40),
            (t3, random) => { t3.TakeBackup(); for (var n = 0; n < 5; n++) t3.StartTurn(random); });
        await Case("events after the position were pruned", (t3, random) => { t3.FinishTurn(random); t3.PruneAll(); });
        long position = 0;
        await Case("events after the position were pruned, but not the one at the position",
            (t3, random) => { t3.FinishTurn(random); t3.Noise(random); t3.PruneAll(except: position); }, (t3, _) => position = t3.Position);
        await Case("the projection is built again and has not caught up", (t3, _) => t3.BuildProjectionAgain(behind: 5));
        await Case("an event does not name its subject", (t3, random) => t3.CorrectWithoutSubject(random));
        await Case("the projection has another version", (t3, _) => t3.NewProjectionVersion());
        // What names the turn is taken out of the log, or written over when it is the last event there.
        await Case("a turn moves to a conversation that is then deleted and emptied", (t3, random) => t3.LoseMovedTurn(random, deletedFirst: false));
        await Case("a conversation is deleted, a turn moves there, and it is emptied", (t3, random) => t3.LoseMovedTurn(random, deletedFirst: true));
        await Case("a turn moves to a conversation known to be deleted, and it is emptied", (t3, random) => t3.LoseMovedTurn(random, deletedFirst: true, known: true),
            (t3, random) => { t3.DeleteBusiest(); t3.NewThread(random); });
        // Not a reason for a full read, but the log is silent about it as well. The new conversation carries
        // the position, which would otherwise be one of the events T3 drops.
        await Case("a deleted conversation is emptied in one go", (t3, _) => t3.PurgeDeleted(1000, true),
            (t3, random) => { t3.DeleteBusiest(); t3.NewThread(random); }, expectFull: false);
        await Case("a deleted conversation loses its first rows", (t3, _) => t3.PurgeDeleted(1, false),
            (t3, random) => { t3.DeleteBusiest(); t3.NewThread(random); }, expectFull: false);
        await Case("a deleted conversation loses the newest turn, and the next one gets its row number", (t3, random) => t3.ReplaceNewestTurn(random),
            (t3, _) => t3.DeleteNewest(), expectFull: false);
        await Case("a conversation is deleted and emptied between two looks",
            (t3, _) => { t3.DeleteBusiest(); t3.PurgeDeleted(1000, true); }, (t3, random) => t3.NewThread(random), expectFull: false);
        Console.WriteLine("PASS T3 history the log cannot prove is read in full");
    }

    public static async Task FullReadCorrectsAnUnloggedChangeAsync()
    {
        using var t3 = new FakeT3();
        var random = new Random(5);
        for (var n = 0; n < 3; n++) t3.NewThread(random);
        for (var n = 0; n < 12; n++) t3.StartTurn(random);
        for (var n = 0; n < 12; n++) t3.FinishTurn(random);
        long now = 1_000;
        var service = Service(t3, () => now);
        await SameAsFreshAsync(service, t3, false, "first read");
        // T3 never does this. If a later version ever did, the half-hourly check has to notice.
        t3.EditTurnWithoutEvent();
        t3.StartTurn(random);
        now += 60_000;
        await service.RefreshOverviewTurnsAsync(new SnapshotRevisionTracker("unlogged"), default);
        Expect(service.FollowedReads == 1, "The new turn was not followed.");
        t3.StartTurn(random);
        now += 30 * 60_000;
        await SameAsFreshAsync(service, t3, false, "after the check");
        Expect(service.FollowDisabled, "A followed turn that disagreed with the database went unnoticed.");
        var reads = service.FollowedReads;
        t3.StartTurn(random);
        await SameAsFreshAsync(service, t3, false, "after following stopped");
        Expect(service.FollowedReads == reads, "The log was trusted again after it had been wrong.");
        Console.WriteLine("PASS T3 full read corrects an unlogged change and stops following");
    }

    public static async Task QuietDatabaseIsNotReadAgainAsync()
    {
        using var t3 = new FakeT3();
        var random = new Random(11);
        for (var n = 0; n < 3; n++) t3.NewThread(random);
        for (var n = 0; n < 12; n++) t3.StartTurn(random);
        long now = 1_000;
        var service = Service(t3, () => now);
        var revisions = new SnapshotRevisionTracker("quiet");
        await service.RefreshOverviewTurnsAsync(revisions, default);
        var first = service.OverviewTurns;
        var revision = revisions.Capture().InputRevisions.T3;
        for (var n = 0; n < 20; n++)
        {
            now += 1_000;
            await service.RefreshOverviewTurnsAsync(revisions, default);
        }
        Expect(service.DatabaseReads == 1 && service.SkippedReads == 20, "A quiet T3 database was opened again.");
        // T3 works, but no turn moves: the published turns and their revision must stay the same objects.
        for (var n = 0; n < 20; n++)
        {
            t3.Noise(random);
            now += 1_000;
            await service.RefreshOverviewTurnsAsync(revisions, default);
        }
        Expect(service.DatabaseReads == 21 && service.FollowedReads == 20, "Unrelated T3 events were not followed.");
        Expect(ReferenceEquals(first, service.OverviewTurns) && revisions.Capture().InputRevisions.T3 == revision,
            "Unrelated T3 events rebuilt the turns or moved the T3 revision.");
        // A new turn leaves the objects of all others alone, also when a reader without the log reads everything again.
        var held = first.Turns.ToHashSet<object>(ReferenceEqualityComparer.Instance);
        t3.StartTurn(random);
        now += 1_000;
        await service.RefreshOverviewTurnsAsync(revisions, default);
        Expect(held.Count == first.Turns.Length && service.OverviewTurns.Turns.Count(turn => !held.Contains(turn)) <= 1,
            "One new turn replaced the objects of unchanged ones.");
        held = service.OverviewTurns.Turns.ToHashSet<object>(ReferenceEqualityComparer.Instance);
        t3.Execute("VACUUM;");
        now += 1_000;
        await service.RefreshOverviewTurnsAsync(revisions, default);
        Expect(service.DatabaseReads - service.FollowedReads == 2 && service.OverviewTurns.Turns.All(held.Contains),
            "A full read replaced the objects of unchanged turns.");
        // A quiet database older than the snapshot lifetime is proved unchanged, not read in full.
        now += 5 * 60_000;
        await service.RefreshOverviewTurnsAsync(revisions, default);
        now += 60 * 60_000;
        await service.RefreshOverviewTurnsAsync(revisions, default);
        Expect(service.DatabaseReads - service.FollowedReads <= 3, "An expired snapshot was read in full more than once.");
        await SameAsFreshAsync(service, t3, false, "quiet database");
        // The check of every half hour is due by now. It must not be what finds the next change.
        for (var n = 0; n < 2; n++)
        {
            t3.StartTurn(random);
            now += 1_000;
            await service.RefreshOverviewTurnsAsync(revisions, default);
        }
        // T3 empties a deleted conversation just before it goes quiet: the next look finds that without another change.
        t3.DeleteBusiest();
        now += 15_000;
        await SameAsFreshAsync(service, t3, false, "deleted conversation");
        t3.PurgeDeleted(1000, true);
        now += 1_000;
        await service.RefreshOverviewTurnsAsync(revisions, default);
        now += 15_000;
        await SameAsFreshAsync(service, t3, false, "emptied conversation");
        var reads = service.DatabaseReads;
        now += 1_000;
        await service.RefreshOverviewTurnsAsync(revisions, default);
        Expect(service.DatabaseReads == reads, "A quiet database was opened again after a purge.");
        Console.WriteLine("PASS T3 quiet database is not read again");
    }

    // T3 can hold one native turn several times, and it rewrites turns for things the overview does not show.
    public static async Task CopiesAndRewritesAsync()
    {
        using var t3 = new FakeT3();
        long now = 1_000;
        var service = Service(t3, () => now);
        async Task IsFollowedAsync(string what)
        {
            var before = service.FollowedReads;
            now += 1_000;
            await SameAsFreshAsync(service, t3, false, what);
            Expect(service.FollowedReads == before + 1, what + ": this was not followed.");
        }
        var at = Clock.AddMinutes(-5);
        t3.CopyOfATurn("a", "one", 10, at);
        t3.CopyOfATurn("b", "one", 20, at);
        t3.CopyOfATurn("c", "two", 30, at);
        await SameAsFreshAsync(service, t3, false, "two copies of a turn");
        // Of equals the first one in the database is shown, also after it was written again.
        t3.CopyOfATurn("a", "one", 40, at);
        await IsFollowedAsync("the first copy was corrected");
        var shown = service.OverviewTurns.Turns;
        t3.CopyOfATurn("c", "two", 30, at, namesModelTwice: true);
        await IsFollowedAsync("a turn was rewritten and looks the same");
        t3.CopyOfATurn("d", "three", 50, at);
        await IsFollowedAsync("another turn");
        Expect(service.OverviewTurns.Turns.Count(turn => !shown.Contains(turn, ReferenceEqualityComparer.Instance)) == 1, "A turn that looks the same is another object.");
        Console.WriteLine("PASS T3 copies of a turn keep their order, and what looks the same stays the same object");
    }

    public static async Task SettingsDoNotDisturbAsync()
    {
        using var t3 = new FakeT3();
        using var other = new FakeT3();
        var random = new Random(17);
        foreach (var each in new[] { t3, other })
        {
            for (var n = 0; n < 3; n++) each.NewThread(random);
            for (var n = 0; n < 8; n++) each.StartTurn(random);
        }
        var good = File.ReadAllText(t3.Settings);
        // A source whose settings cannot be read is read in full every time. All of them then keep the slower pace.
        File.WriteAllText(other.Settings, "{broken");
        long now = 1_000;
        Action? meanwhile = null;
        var service = new T3CodeAnalyticsService([t3.Home, other.Home], () => Clock)
            { MonotonicMilliseconds = () => { meanwhile?.Invoke(); return now; } };
        async Task RefreshAsync()
        {
            t3.StartTurn(random);
            now += 1_000;
            await service.RefreshOverviewTurnsAsync(new SnapshotRevisionTracker("settings"), default);
        }
        await RefreshAsync();
        await RefreshAsync();
        Expect(service.FollowedReads == 1 && !service.FollowsEverySource, "A source that is read in full every time did not slow the others down.");
        File.WriteAllText(other.Settings, good);
        await RefreshAsync();
        await RefreshAsync();
        Expect(service.FollowsEverySource, "Both sources can be followed again.");
        // T3 saves its settings while the half-hourly check is reading the database.
        now += 30 * 60_000;
        meanwhile = () =>
        {
            meanwhile = null;
            File.WriteAllText(t3.Settings, good.Replace("\"school\"", "\"college\""));
        };
        await RefreshAsync();
        Expect(meanwhile is null && !service.FollowDisabled, "Saved settings were taken for a mistake in the log.");
        await RefreshAsync();
        var followed = service.FollowedReads;
        await RefreshAsync();
        Expect(service.FollowedReads == followed + 1 && service.FollowsEverySource, "The log was not followed after the settings were saved.");
        var fresh = new T3CodeAnalyticsService([t3.Home, other.Home], () => Clock);
        await fresh.RefreshOverviewTurnsAsync(new SnapshotRevisionTracker("fresh"), default);
        Expect(service.OverviewTurns.Turns.SequenceEqual(fresh.OverviewTurns.Turns), "The followed turns differ from a full read.");
        Console.WriteLine("PASS T3 settings neither speed up a full read nor stop following");
    }

    private static T3CodeAnalyticsService Service(FakeT3 t3, Func<long> monotonic) =>
        new([t3.Home], () => Clock) { MonotonicMilliseconds = monotonic };

    private static async Task SameAsFreshAsync(T3CodeAnalyticsService service, FakeT3 t3, bool detail, string when)
    {
        await service.RefreshOverviewTurnsAsync(new SnapshotRevisionTracker("followed"), default);
        var fresh = new T3CodeAnalyticsService([t3.Home], () => Clock);
        await fresh.RefreshOverviewTurnsAsync(new SnapshotRevisionTracker("fresh"), default);
        var (a, b) = (service.OverviewTurns, fresh.OverviewTurns);
        Expect(a.Complete == b.Complete && a.Turns.Length == b.Turns.Length, $"{when}: {a.Turns.Length} turns instead of {b.Turns.Length}.");
        for (var n = 0; n < a.Turns.Length; n++)
            Expect(a.Turns[n] == b.Turns[n], $"{when}: turn {n} differs.\n{a.Turns[n]}\n{b.Turns[n]}");
        if (!detail) return;
        var (page, full) = (await DetailAsync(service), await DetailAsync(fresh));
        if (page == full) return;
        var at = page.Zip(full).TakeWhile(pair => pair.First == pair.Second).Count();
        string Around(string text) => text[Math.Max(0, at - 300)..Math.Min(text.Length, at + 200)];
        throw new InvalidOperationException($"{when}: the T3 page differs.\nfollowed {Around(page)}\nfull     {Around(full)}");
    }

    private static async Task<string> DetailAsync(T3CodeAnalyticsService service)
    {
        var overview = await service.GetOverviewAsync("all");
        return JsonSerializer.Serialize(overview with
        {
            Coverage = overview.Coverage with { NativeFilesRead = 0, NativeBytesRead = 0, NativeCacheHits = 0 }
        });
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    /// <summary>
    /// T3's own table layout, written the way T3 writes it: one event per change, and the projection
    /// row and the reached position in the same transaction.
    /// </summary>
    internal sealed class FakeT3 : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "tokenscope-t3-follow", Guid.NewGuid().ToString("N"));
        private readonly string _database;
        private SqliteConnection _db;
        private readonly List<string> _threads = [];
        private readonly HashSet<string> _deleted = [];
        private int _next;
        public string Home { get; }
        public string Settings => Path.Combine(Home, "userdata", "settings.json");
        public string Last { get; private set; } = "";

        public FakeT3(string? home = null)
        {
            Home = home ?? Path.Combine(_root, "t3");
            var userdata = Path.Combine(Home, "userdata");
            Directory.CreateDirectory(userdata);
            File.WriteAllText(Path.Combine(userdata, "settings.json"), """
                {"providerInstances":{"codex":{"driver":"codex","enabled":true},"school":{"driver":"claudeAgent","enabled":true},
                 "spare":{"driver":"claudeAgent","enabled":false},"opencode-go":{"driver":"opencode","enabled":true}}}
                """);
            _database = Path.Combine(userdata, "statev2.sqlite");
            _db = Open();
            Execute("PRAGMA journal_mode=WAL;");
            Execute("""
                CREATE TABLE effect_sql_migrations (migration_id integer PRIMARY KEY NOT NULL, created_at datetime NOT NULL DEFAULT current_timestamp, name VARCHAR(255) NOT NULL);
                INSERT INTO effect_sql_migrations(migration_id, name) VALUES (164, 'latest');
                CREATE TABLE orchestration_events (sequence INTEGER PRIMARY KEY AUTOINCREMENT, event_id TEXT NOT NULL UNIQUE, aggregate_kind TEXT NOT NULL,
                    stream_id TEXT NOT NULL, stream_version INTEGER NOT NULL, event_type TEXT NOT NULL, occurred_at TEXT NOT NULL, command_id TEXT,
                    causation_event_id TEXT, correlation_id TEXT, actor_kind TEXT NOT NULL, payload_json TEXT NOT NULL, metadata_json TEXT NOT NULL,
                    application_event_version INTEGER NOT NULL DEFAULT 1);
                CREATE UNIQUE INDEX idx_orch_events_stream_version ON orchestration_events(aggregate_kind, stream_id, stream_version);
                CREATE TABLE orchestration_v2_projection_metadata (projection_name TEXT PRIMARY KEY, schema_version INTEGER NOT NULL, last_sequence INTEGER NOT NULL, updated_at TEXT NOT NULL);
                INSERT INTO orchestration_v2_projection_metadata VALUES ('event-log-pruned-through', 2, 0, '');
                CREATE TABLE orchestration_v2_projection_threads (thread_id TEXT PRIMARY KEY, deleted_at TEXT, payload_json TEXT NOT NULL);
                CREATE TABLE orchestration_v2_projection_provider_threads (provider_thread_id TEXT PRIMARY KEY, thread_id TEXT, payload_json TEXT NOT NULL, driver TEXT, provider_instance_id TEXT);
                CREATE TABLE orchestration_v2_projection_provider_turns (provider_turn_id TEXT PRIMARY KEY, thread_id TEXT NOT NULL, provider_thread_id TEXT NOT NULL,
                    run_attempt_id TEXT, status TEXT NOT NULL, started_at TEXT, completed_at TEXT, payload_json TEXT NOT NULL);
                CREATE INDEX orchestration_v2_projection_provider_turns_thread_idx ON orchestration_v2_projection_provider_turns(thread_id);
                CREATE TABLE orchestration_v2_projection_run_attempts (attempt_id TEXT PRIMARY KEY, thread_id TEXT NOT NULL, run_id TEXT NOT NULL, payload_json TEXT NOT NULL);
                CREATE TABLE orchestration_v2_projection_runs (run_id TEXT PRIMARY KEY, thread_id TEXT NOT NULL, payload_json TEXT NOT NULL);
                """);
        }

        public void Random(Random random)
        {
            switch (random.Next(100))
            {
                case < 6: NewThread(random); break;
                case < 24: StartTurn(random); break;
                case < 34: Tick(random); break;
                case < 52: FinishTurn(random); break;
                case < 60: CorrectTurn(random); break;
                case < 64: MoveTurn(random); break;
                case < 70: EditProviderThread(random); break;
                case < 75: EditRun(random); break;
                case < 79: EditAttempt(random); break;
                case < 90: Noise(random); break;
                case < 93: Unknown(random); break;
                case < 96: DeleteThread(random); break;
                default: Purge(random); break;
            }
        }

        public void NewThread(Random random)
        {
            var thread = Id("thread");
            _threads.Add(thread);
            Change("thread.created", thread, new { id = thread }, () =>
                Execute("INSERT INTO orchestration_v2_projection_threads VALUES ($a, NULL, '{}');", thread));
            for (var n = random.Next(1, 3); n > 0; n--) WriteProviderThread(random, thread, Id("pt"));
        }

        private void WriteProviderThread(Random random, string thread, string id)
        {
            var driver = Drivers[random.Next(Drivers.Length)];
            var instance = driver switch { "claudeAgent" => random.Next(2) == 0 ? "school" : "claudeAgent", "opencode" => "opencode-go", _ => driver };
            // Copies of one native conversation in two T3 threads are merged, in row order.
            var native = random.Next(6) == 0 ? null : random.Next(4) == 0 ? "shared-native" : driver == "codex" && random.Next(5) == 0 ? " " : "Native-" + id;
            Change("provider-thread.updated", thread, new { id, appThreadId = thread }, () => Execute("""
                INSERT INTO orchestration_v2_projection_provider_threads VALUES ($a,$b,$c,$d,$e) ON CONFLICT(provider_thread_id) DO UPDATE SET
                    payload_json=excluded.payload_json, driver=excluded.driver, provider_instance_id=excluded.provider_instance_id;
                """, id, thread, JsonSerializer.Serialize(new { nativeThreadRef = new { nativeId = native } }), driver, instance));
        }

        /// <summary>A conversation of its own with one finished turn.</summary>
        public void CompletedTurn(string driver, int input, int output, DateTimeOffset at)
        {
            var (thread, provider, turn) = (Id("thread"), Id("pt"), Id("turn"));
            Change("thread.created", thread, new { id = thread }, () =>
                Execute("INSERT INTO orchestration_v2_projection_threads VALUES ($a, NULL, '{}');", thread));
            Change("provider-thread.updated", thread, new { id = provider, appThreadId = thread }, () =>
                Execute("INSERT INTO orchestration_v2_projection_provider_threads VALUES ($a,$b,$c,$d,$d);", provider, thread,
                    JsonSerializer.Serialize(new { nativeThreadRef = new { nativeId = "Native-" + provider } }), driver));
            Change("provider-turn.updated", thread, new { id = turn }, () =>
                Execute("INSERT INTO orchestration_v2_projection_provider_turns VALUES ($a,$b,$c,NULL,'completed',$d,$d,$e);", turn, thread, provider,
                    at.ToString("O"), JsonSerializer.Serialize(new { id = turn, nativeTurnRef = new { nativeId = "Turn-" + turn },
                        turnTokenUsage = new { usageScope = "main_agent", usageStatus = "complete", inputTokens = input, outputTokens = output } })));
        }

        /// <summary>One of the records of a native turn, in a conversation of its own. The same name again writes it anew.</summary>
        public void CopyOfATurn(string name, string native, int input, DateTimeOffset at, bool namesModelTwice = false)
        {
            var (thread, provider, turn) = ("thread-" + name, "pt-" + name, "turn-" + name);
            Change("provider-turn.updated", thread, new { id = turn }, () =>
            {
                Execute("INSERT OR IGNORE INTO orchestration_v2_projection_provider_threads VALUES ($a,$b,$c,$d,$d);", provider, thread,
                    JsonSerializer.Serialize(new { nativeThreadRef = new { nativeId = "Native-" + native } }), "antigravity");
                Execute("""
                    INSERT INTO orchestration_v2_projection_provider_turns VALUES ($a,$b,$c,NULL,'completed',$d,$d,$e)
                        ON CONFLICT(provider_turn_id) DO UPDATE SET payload_json=excluded.payload_json;
                    """, turn, thread, provider, at.ToString("O"), JsonSerializer.Serialize(new { id = turn, model = Models[3], nativeTurnRef = new { nativeId = "Turn-" + native },
                        turnTokenUsage = new { usageScope = "main_agent", usageStatus = "complete", inputTokens = input, outputTokens = 1, models = namesModelTwice ? new[] { Models[3] } : [] } }));
            });
        }

        public void StartTurn(Random random)
        {
            if (Pick(random, "SELECT provider_thread_id, thread_id FROM orchestration_v2_projection_provider_threads") is not [var provider, var thread]) return;
            var (run, attempt, turn) = (Id("run"), Id("attempt"), Id("turn"));
            Change("run.created", thread!, new { id = run }, () => WriteRun(random, run, thread!));
            Change("run-attempt.created", thread!, new { id = attempt, runId = run }, () =>
                Execute("INSERT INTO orchestration_v2_projection_run_attempts VALUES ($a,$b,$c,'{}');", attempt, thread, run));
            // A resumed conversation can bring in a turn far older than anything seen so far.
            var at = random.Next(8) == 0 ? Clock.AddDays(-random.Next(30, 400)) : Clock.AddMinutes(-random.Next(1, 4000));
            WriteTurn(random, turn, thread!, provider!, random.Next(10) == 0 ? null : attempt, at, null, usage: null);
        }

        private void WriteRun(Random random, string run, string thread) => Execute("""
            INSERT INTO orchestration_v2_projection_runs VALUES ($a,$b,$c) ON CONFLICT(run_id) DO UPDATE SET payload_json=excluded.payload_json;
            """, run, thread, random.Next(8) == 0 ? "{broken" : JsonSerializer.Serialize(new { modelSelection = new { model = Models[random.Next(Models.Length)] } }));

        private void WriteTurn(Random random, string turn, string thread, string provider, string? attempt,
            DateTimeOffset at, DateTimeOffset? done, object? usage, string type = "provider-turn.updated", bool named = true)
        {
            var native = random.Next(8) == 0 ? "shared-turn" : random.Next(9) == 0 ? null : "Turn-" + turn;
            var model = random.Next(3) == 0 ? null : Models[random.Next(Models.Length)];
            var body = random.Next(25) == 0 ? "{broken" : JsonSerializer.Serialize(new { id = turn, model, nativeTurnRef = new { nativeId = native }, turnTokenUsage = usage });
            Change(type, thread, named ? new { id = turn } : new { note = "no subject" }, () => Execute("""
                INSERT INTO orchestration_v2_projection_provider_turns VALUES ($a,$b,$c,$d,$e,$f,$g,$h) ON CONFLICT(provider_turn_id) DO UPDATE SET
                    thread_id=excluded.thread_id, provider_thread_id=excluded.provider_thread_id, run_attempt_id=excluded.run_attempt_id, status=excluded.status,
                    started_at=excluded.started_at, completed_at=excluded.completed_at, payload_json=excluded.payload_json;
                """, turn, thread, provider, attempt, done is null ? "running" : "completed", at.ToString("O"), done?.ToString("O"), body));
        }

        private static object? Usage(Random random) => random.Next(6) switch
        {
            0 => null,
            1 => new { usageScope = "main_agent", usageStatus = "partial", inputTokens = random.Next(9000) },
            2 => new { usageScope = "main_agent", usageStatus = "unavailable" },
            _ => new { usageScope = "main_agent", usageStatus = "complete", inputTokens = random.Next(90_000), cachedInputTokens = random.Next(9000),
                outputTokens = random.Next(4000), models = random.Next(3) == 0 ? new[] { Models[random.Next(Models.Length)], Models[random.Next(Models.Length)] } : [] }
        };

        private void Rewrite(Random random, string sql, string type = "provider-turn.updated", bool move = false, bool named = true)
        {
            if (Pick(random, sql) is not [var turn, var thread, var provider, var attempt, var started]) return;
            // A turn and everything it points to always sit in one conversation.
            if (move && Pick(random, "SELECT provider_thread_id, thread_id FROM orchestration_v2_projection_provider_threads") is [var other, var owner])
                (provider, attempt, thread) = (other, owner == thread ? attempt : null, owner);
            var at = DateTimeOffset.Parse(started!);
            WriteTurn(random, turn!, thread!, provider!, attempt, at, at.AddSeconds(random.Next(1, 5000)), Usage(random), type, named);
        }

        private const string AnyTurn = "SELECT provider_turn_id, thread_id, provider_thread_id, run_attempt_id, started_at FROM orchestration_v2_projection_provider_turns";
        public void FinishTurn(Random random) => Rewrite(random, AnyTurn + " WHERE status='running'");
        private void CorrectTurn(Random random) => Rewrite(random, AnyTurn + " WHERE status='completed'");
        private void MoveTurn(Random random) => Rewrite(random, AnyTurn, move: true);
        private void Unknown(Random random) => Rewrite(random, AnyTurn, type: "provider-turn-segment.recorded", named: false);
        public void CorrectWithoutSubject(Random random) => Rewrite(random, AnyTurn, named: false);

        private void Tick(Random random)
        {
            if (Pick(random, "SELECT provider_turn_id, thread_id FROM orchestration_v2_projection_provider_turns WHERE status='running'") is [var turn, var thread])
                Change("provider-turn.updated", thread!, new { id = turn }, () => Execute("""
                    UPDATE orchestration_v2_projection_provider_turns SET payload_json = CASE WHEN json_valid(payload_json)
                        THEN json_set(payload_json, '$.tokenUsage', json('{"used":1}')) ELSE payload_json END WHERE provider_turn_id = $a;
                    """, turn));
        }

        private void EditProviderThread(Random random)
        {
            if (Pick(random, "SELECT provider_thread_id, thread_id FROM orchestration_v2_projection_provider_threads") is not [var id, var thread]) return;
            if (random.Next(2) == 0) WriteProviderThread(random, thread!, id!);
            else Change("provider-thread.updated", thread!, new { id }, () => { });
        }

        private void EditRun(Random random)
        {
            if (Pick(random, "SELECT run_id, thread_id FROM orchestration_v2_projection_runs") is not [var run, var thread]) return;
            if (random.Next(3) == 0) Change("run.output-submitted", thread!, new { runId = run }, () => WriteRun(random, run!, thread!));
            else Change("run.updated", thread!, new { id = run }, () => WriteRun(random, run!, thread!));
        }

        private void EditAttempt(Random random)
        {
            if (Pick(random, "SELECT attempt_id, thread_id FROM orchestration_v2_projection_run_attempts") is [var attempt, var thread]
                && Pick(random, $"SELECT run_id FROM orchestration_v2_projection_runs WHERE thread_id='{thread}'") is [var run])
                Change("run-attempt.updated", thread!, new { id = attempt }, () =>
                    Execute("UPDATE orchestration_v2_projection_run_attempts SET run_id=$b WHERE attempt_id=$a;", attempt, run));
        }

        public void Noise(Random random) => Change(random.Next(4) switch
            { 0 => "node.updated", 1 => "turn-item.updated", 2 => "message.updated", _ => "thread.metadata-updated" },
            _threads[random.Next(_threads.Count)], new { id = "anything", text = new string('x', random.Next(6000)) }, () => { });

        private void DeleteThread(Random random)
        {
            if (Pick(random, "SELECT thread_id FROM orchestration_v2_projection_threads WHERE deleted_at IS NULL") is [var thread] && _threads.Count > 3)
                Delete(thread!);
        }

        private void Delete(string thread)
        {
            _threads.Remove(thread);
            _deleted.Add(thread);
            Change("thread.deleted", thread, new { id = thread }, () =>
                Execute("UPDATE orchestration_v2_projection_threads SET deleted_at='2026-12-21T00:00:00Z' WHERE thread_id=$a;", thread));
        }

        // T3 empties a deleted conversation in batches, without appending an event, and keeps its last event.
        private void Purge(Random random)
        {
            if (_deleted.Count == 0) return;
            var batch = random.Next(3) == 0 ? 1 : 1000;
            Purge(_deleted.ElementAt(random.Next(_deleted.Count)), batch, batch > 1 || random.Next(2) == 0);
        }

        private void Purge(string thread, int batch, bool events)
        {
            Last = "purge";
            using var tx = _db.BeginTransaction();
            foreach (var table in new[] { "provider_turns", "provider_threads", "run_attempts", "runs" })
                Execute($"DELETE FROM orchestration_v2_projection_{table} WHERE rowid IN (SELECT rowid FROM orchestration_v2_projection_{table} WHERE thread_id=$a LIMIT {batch});", thread);
            if (events)
            {
                Execute("UPDATE orchestration_events SET event_type='thread.deleted', payload_json='{}' WHERE sequence=(SELECT MAX(sequence) FROM orchestration_events WHERE stream_id=$a);", thread);
                Execute("DELETE FROM orchestration_events WHERE stream_id=$a AND event_type NOT IN ('thread.created','thread.deleted');", thread);
            }
            tx.Commit();
        }

        public void DeleteBusiest() =>
            Delete(Rows("SELECT thread_id FROM orchestration_v2_projection_provider_turns GROUP BY 1 ORDER BY COUNT(*) DESC, 1 LIMIT 1")[0][0]!);

        public void DeleteNewest() =>
            Delete(Rows("SELECT thread_id FROM orchestration_v2_projection_provider_turns ORDER BY rowid DESC LIMIT 1")[0][0]!);

        public void ReplaceNewestTurn(Random random)
        {
            var newest = Rows("SELECT provider_turn_id, thread_id, provider_thread_id FROM orchestration_v2_projection_provider_turns ORDER BY rowid DESC LIMIT 1")[0];
            Execute("DELETE FROM orchestration_v2_projection_provider_turns WHERE provider_turn_id=$a;", newest[0]);
            WriteTurn(random, Id("turn"), newest[1]!, newest[2]!, null, Clock.AddMinutes(-3), null, null);
        }

        public void PurgeDeleted(int batch, bool events)
        {
            foreach (var thread in _deleted) Purge(thread, batch, events);
        }

        // A turn goes over to another conversation, and that one is emptied before anybody has looked again.
        public void LoseMovedTurn(Random random, bool deletedFirst, bool known = false)
        {
            var turn = Rows($"""
                SELECT turn.provider_turn_id, turn.started_at, other.provider_thread_id, other.thread_id FROM orchestration_v2_projection_provider_turns AS turn
                JOIN orchestration_v2_projection_threads AS home ON home.thread_id = turn.thread_id AND home.deleted_at IS NULL
                JOIN orchestration_v2_projection_provider_threads AS other ON other.thread_id <> turn.thread_id
                JOIN orchestration_v2_projection_threads AS target ON target.thread_id = other.thread_id AND target.deleted_at IS {(known ? "NOT NULL" : "NULL")}
                ORDER BY 1, 3 LIMIT 1
                """)[0];
            var at = DateTimeOffset.Parse(turn[1]!);
            if (deletedFirst && !known) Delete(turn[3]!);
            WriteTurn(random, turn[0]!, turn[3]!, turn[2]!, null, at, at.AddSeconds(9), Usage(random));
            if (!deletedFirst) Delete(turn[3]!);
            Purge(turn[3]!, 1000, events: true);
        }

        public void DropOldestTurn() =>
            Execute("DELETE FROM orchestration_v2_projection_provider_turns WHERE rowid=(SELECT MIN(rowid) FROM orchestration_v2_projection_provider_turns);");

        public void Migrate() => Execute("""
            BEGIN;
            UPDATE orchestration_v2_projection_provider_turns SET payload_json=json_set(payload_json,'$.model','migrated-model') WHERE json_valid(payload_json);
            INSERT INTO effect_sql_migrations(migration_id, name) VALUES (165, 'rewrite');
            COMMIT;
            """);

        public void NewProjectionVersion() => Execute("""
            BEGIN;
            UPDATE orchestration_v2_projection_provider_turns SET payload_json=json_set(payload_json,'$.model','other-version') WHERE json_valid(payload_json);
            UPDATE orchestration_v2_projection_metadata SET schema_version=3 WHERE projection_name='thread-projections';
            COMMIT;
            """);

        public void EditTurnWithoutEvent() => Execute("""
            UPDATE orchestration_v2_projection_provider_turns SET payload_json=json_set(payload_json,'$.model','unlogged-model') WHERE json_valid(payload_json);
            """);

        public void PruneAll(long except = 0) => Execute($"""
            BEGIN;
            UPDATE orchestration_v2_projection_metadata SET last_sequence=(SELECT MAX(sequence) FROM orchestration_events) WHERE projection_name='event-log-pruned-through';
            DELETE FROM orchestration_events WHERE sequence < (SELECT MAX(sequence) FROM orchestration_events) AND sequence <> {except};
            COMMIT;
            """);

        public long Position => long.Parse(Rows("SELECT CAST(MAX(sequence) AS TEXT) FROM orchestration_events")[0][0]!);

        // The log stays as it is; the rows are replayed from it and stop somewhere on the way.
        public void BuildProjectionAgain(int behind) => Execute($"""
            BEGIN;
            UPDATE orchestration_v2_projection_provider_turns SET payload_json=json_set(payload_json,'$.model','replayed-model') WHERE json_valid(payload_json);
            UPDATE orchestration_v2_projection_metadata SET last_sequence=last_sequence-{behind} WHERE projection_name='thread-projections';
            COMMIT;
            """);

        public void TakeBackup()
        {
            Close();
            File.Copy(_database, _database + ".backup");
            _db = Open();
        }

        public void RestoreBackup(int more)
        {
            Close();
            File.Copy(_database + ".backup", _database, overwrite: true);
            _db = Open();
            var random = new Random(77);
            for (var n = 0; n < more; n++) StartTurn(random);
            if (more == 0) Execute("PRAGMA user_version=9;");
        }

        private void Change(string type, string stream, object payload, Action write)
        {
            Last = type;
            using var tx = _db.BeginTransaction();
            write();
            Execute("""
                INSERT INTO orchestration_events(event_id, aggregate_kind, stream_id, stream_version, event_type, occurred_at, actor_kind, payload_json, metadata_json, application_event_version)
                VALUES ($a, 'thread', $b, COALESCE((SELECT MAX(stream_version)+1 FROM orchestration_events WHERE stream_id=$b), 0), $c, '', 'server', $d, '{}', 2);
                """, Guid.NewGuid().ToString("N"), stream, type, JsonSerializer.Serialize(payload));
            Execute("""
                INSERT INTO orchestration_v2_projection_metadata SELECT 'thread-projections', 2, MAX(sequence), '' FROM orchestration_events WHERE true
                    ON CONFLICT(projection_name) DO UPDATE SET last_sequence=excluded.last_sequence;
                """);
            tx.Commit();
        }

        private string Id(string kind) => $"{kind}-{++_next:D5}";

        private string?[]? Pick(Random random, string sql)
        {
            var rows = Rows(sql + " ORDER BY 1");
            return rows.Count == 0 ? null : rows[random.Next(rows.Count)];
        }

        private List<string?[]> Rows(string sql)
        {
            using var command = _db.CreateCommand();
            command.CommandText = sql;
            using var reader = command.ExecuteReader();
            var rows = new List<string?[]>();
            while (reader.Read()) rows.Add(Enumerable.Range(0, reader.FieldCount).Select(i => reader.IsDBNull(i) ? null : reader.GetString(i)).ToArray());
            return rows;
        }

        public void Execute(string sql, params string?[] values)
        {
            using var command = _db.CreateCommand();
            command.CommandText = sql;
            for (var n = 0; n < values.Length; n++) command.Parameters.AddWithValue("$" + (char)('a' + n), (object?)values[n] ?? DBNull.Value);
            command.ExecuteNonQuery();
        }

        private SqliteConnection Open()
        {
            var db = new SqliteConnection($"Data Source={_database};Pooling=False");
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "PRAGMA synchronous=OFF;";
            command.ExecuteNonQuery();
            return db;
        }

        private void Close()
        {
            Execute("PRAGMA wal_checkpoint(TRUNCATE);");
            _db.Dispose();
        }

        public void Dispose()
        {
            _db.Dispose();
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
    }
}
