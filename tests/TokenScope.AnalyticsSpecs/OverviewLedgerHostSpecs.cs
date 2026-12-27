using System.Reflection;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Analytics;
using TokenScope.Core.Collectors;
using TokenScope.Core.Configuration;
using TokenScope.Core.Domain;
using TokenScope.Core.Hosting;
using TokenScope.Core.Ingestion;
using TokenScope.Core.Monitoring;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;

/// <summary>
/// The OpenAI ledger as the running service keeps it for the overview: whether the stored one is still the one that
/// has been read, and whether what was added to it is all there is to add.
/// </summary>
internal static partial class OverviewLedgerHostSpecs
{
    private static void Check(bool pass, string message)
    {
        if (!pass) throw new InvalidOperationException(message);
    }

    private sealed class World : IAsyncDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("tokenscope-overview-ledger-");
        private readonly CodexCollector _collector;
        private int _samples;
        public FixtureSources Sources { get; }
        public TelemetryRepository Repository { get; }
        public LocalDashboardHost Host { get; }
        public string Ledger => Path.Combine(_root.FullName, "codex.db");
        public DateTimeOffset Now { get; } = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());

        private World()
        {
            Sources = FixtureSources.Open(_root.FullName);
            Directory.CreateDirectory(Sources.CodexSessionsRoot);
            Repository = new(Ledger);
            _collector = new(new CodexCollectorOptions { SessionsRoot = Sources.CodexSessionsRoot, CaptureMessageContent = false, EnableFileSystemWatcher = false },
                new TelemetryIngestor(new CodexEventParser(), Repository), Repository);
            Host = new(Repository, _collector, new SettingsStore(Path.Combine(_root.FullName, "settings.json")), new CodexProcessMonitor(),
                Directory.CreateDirectory(Path.Combine(_root.FullName, "web")).FullName, sessionTitleIndex: new CodexSessionTitleIndex(Repository, Sources.CodexSessionIndex));
            Host.AttachFixtureSources(Sources);
        }

        public static async Task<World> CreateAsync()
        {
            var world = new World();
            await world.Repository.InitializeAsync();
            return world;
        }

        public async ValueTask DisposeAsync()
        {
            await Host.DisposeAsync();
            await _collector.DisposeAsync();
            Repository.ClearIdleConnectionPool();
            SqliteConnection.ClearAllPools();
            _root.Delete(recursive: true);
        }

        /// <summary>The first run over the files is through: what is in the ledger now counts as complete.</summary>
        public void FirstRunIsOver() => ((TaskCompletionSource)typeof(CodexCollector)
            .GetField("_warmIndexCompletion", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(_collector)!).SetResult();

        /// <summary>A response of 16 tokens, in a conversation of its own if nothing else is said.</summary>
        public async Task UseAsync(string name, string? conversation = null)
        {
            var (id, session, file, n) = ("sample-" + name, conversation ?? name, Path.Combine(Sources.CodexSessionsRoot, name + ".jsonl"), ++_samples);
            var usage = new TokenUsage(16, 0, 0, 0, 0, 16);
            await Repository.CommitCollectorTokenBatchAsync([new TokenSample(id, "codex", session, Now.AddMinutes(-30).AddSeconds(n), usage, usage, false,
                    ProvenanceGrade.LocalExact) { LogicalEventKey = id, TokenOrdinal = n, SemanticFingerprint = id }],
                new(file, 100, 100, Now, null, Now), new("codex", file, 100, "batch-" + n, Now));
        }
    }

    // The revision counts what the application stores. That somebody put an older copy back shows in the file alone.
    public static async Task LedgerPutBackAsync()
    {
        await using var world = await World.CreateAsync();
        var read = typeof(LocalDashboardHost).GetMethod("ReadCachedCodexLedgerAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
            .CreateDelegate<Func<DateTimeOffset, CancellationToken, Task<OverviewLedger>>>(world.Host);
        async Task<OverviewLedger> Is(string when, string expected)
        {
            static string Sessions(OverviewLedger ledger) => string.Join(" ", ledger.Rows.Select(row => row.Session).Order(StringComparer.Ordinal));
            var kept = await read(world.Now, default);
            var full = await world.Repository.ReadOverviewCodexForCacheAsync(world.Now, default);
            Check(Sessions(full) == expected && Sessions(kept) == expected && kept.Rows.Sum(row => row.Tokens) == 16 * kept.Rows.Length,
                $"{when}: the overview knows {Sessions(kept)}, the ledger holds {Sessions(full)}, and it should be {expected}.");
            return kept;
        }
        await using var file = new SqliteConnection($"Data Source={world.Ledger};Pooling=False");
        await using var copy = new SqliteConnection("Data Source=:memory:");
        await file.OpenAsync();
        await copy.OpenAsync();

        await world.UseAsync("a");
        await Is("one conversation", "a");
        file.BackupDatabase(copy);
        await world.UseAsync("b");
        var both = await Is("two conversations", "a b");
        Check(ReferenceEquals(both, await read(world.Now, default)), "A ledger that nobody has changed was read again.");
        world.Host._snapshotRevisions.Advance(SnapshotSource.Claude, scopeChanged: true);
        world.Host._snapshotRevisions.Advance(SnapshotSource.Codex, scopeChanged: true);
        Check(ReferenceEquals(both, await read(world.Now, default)), "Another account had the whole ledger read again.");
        copy.BackupDatabase(file);
        await Is("the older copy is back", "a");
        await world.UseAsync("c");
        await Is("a conversation more", "a c");
        // Something is stored before anybody has read the copy, so the ledger seems to have grown by one conversation.
        copy.BackupDatabase(file);
        await world.UseAsync("d");
        await Is("the older copy is back and goes on", "a d");

        Check(!(await read(world.Now, default)).Complete, "The ledger counts as complete before the first run over the files is through.");
        world.FirstRunIsOver();
        var complete = await read(world.Now, default);
        Check(complete.Complete, "The first run is through, and the ledger still does not count as complete.");
        await using (var command = file.CreateCommand())
        {
            command.CommandText = "DELETE FROM token_samples WHERE session_id = 'a';";
            Check(await command.ExecuteNonQueryAsync() == 1, "There was no row to take out.");
        }
        var left = await world.Repository.ReadOverviewCodexAsync(world.Now, default, world.Now.AddDays(1), complete, ["a"], world.Repository.OverviewUsageRevision);
        Check(left.Rows is [{ Session: "d" }], "A conversation without any row left is still counted.");
        // Two ways of writing one conversation are one conversation. Reading either by itself would lose the other.
        copy.BackupDatabase(file);
        await world.UseAsync("e", "talk");
        await world.UseAsync("f", "TALK");
        await Is("a conversation written in two ways", "a talk talk");
        await world.UseAsync("g", "talk");
        await Is("one of the two goes on", "a talk talk talk");
        Console.WriteLine("PASS an older copy of the OpenAI ledger is noticed");
    }

    /// <summary>
    /// Whatever is written to the ledger, and in whatever order: the rows that are kept are the ones a full read
    /// finds, and the days counted from them show what a projection from the start shows.
    /// </summary>
    public static async Task RandomLedgerAsync()
    {
        var (compared, local, whole) = (0, 0L, 0L);
        await RandomSeeds.RunAsync("OpenAI ledger", 5, async seed =>
        {
            await using var world = await World.CreateAsync();
            var random = new Random(unchecked(seed * 104_729));
            await using var rollouts = new Rollouts(world, random);
            await rollouts.StartAsync();
            var read = typeof(LocalDashboardHost).GetMethod("ReadCachedCodexLedgerAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
                .CreateDelegate<Func<DateTimeOffset, CancellationToken, Task<OverviewLedger>>>(world.Host);
            var cache = typeof(LocalDashboardHost).GetField("_codexLedgerCache", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var projection = new OverviewProjection();
            for (var step = 0; step < 70; step++)
            {
                for (var n = random.Next(4) == 0 ? random.Next(2, 6) : 1; n > 0; n--) await rollouts.ChangeAsync();
                // A second request may carry a clock that is a little behind, and the clock of the PC may be put back.
                var at = random.Next(15) == 0 ? rollouts.Now.AddHours(-random.Next(1, 40)) : rollouts.Now.AddMilliseconds(-random.Next(0, 3) * 700);
                var kept = await read(at, default);
                // Rows from a clock that is ahead are read up to a day before their time comes.
                var held = cache.GetValue(world.Host)!;
                var through = (DateTimeOffset)held.GetType().GetProperty("Through")!.GetValue(held)!;
                var full = await world.Repository.ReadOverviewCodexAsync(at, default, through > at ? through : at);
                var where = $"seed {seed}, step {step} after {rollouts.Last} at {at:O}";
                // A model is only shown for the last two days, and is not taken from a row that has just left them.
                IEnumerable<string> Rows(OverviewLedger ledger) => ledger.Rows.Select(row => (row.At < at.AddHours(-48) ? row with { Model = null } : row).ToString()).Order(StringComparer.Ordinal);
                var (a, b) = (Rows(kept).ToArray(), Rows(full).ToArray());
                Check(a.SequenceEqual(b), $"{where}: {a.Length} rows are kept and {b.Length} are in the ledger.\nonly kept: {string.Join("; ", a.Except(b).Take(3))}\nonly in the ledger: {string.Join("; ", b.Except(a).Take(3))}");
                Check(kept.Anchors.Count == full.Anchors.Count && full.Anchors.All(turn => kept.Anchors.GetValueOrDefault(turn.Key) == turn.Value), $"{where}: the kept turns are not the ledger's.");
                var query = new OverviewQuery("bootstrap", AnalyticsCalendar.Resolve(random.Next(4) == 0 ? "Asia/Shanghai" : "America/New_York"));
                OverviewQuota none = new([], []);
                Check(JsonSerializer.Serialize(projection.Build(query, at, kept, OverviewLedger.Missing, OverviewT3.Missing, none))
                    == JsonSerializer.Serialize(ReferenceOverviewProjector.Build(query, at, full, OverviewLedger.Missing, OverviewT3.Missing, none)), $"{where}: the overview differs.");
                Interlocked.Increment(ref compared);
            }
            long Count(string what) => world.Repository.CollectorMetrics!.Snapshot().Operations.SingleOrDefault(o => o.Operation == "overview.usage.codex." + what)?.Count ?? 0;
            Interlocked.Add(ref local, Count("sessions"));
            Interlocked.Add(ref whole, Count("read"));
        });
        Check(local > compared / 4, $"Hardly a change was read by itself: {local} of {compared}, {whole} full reads.");
        Console.WriteLine($"PASS the kept OpenAI ledger equals a full read ({compared} compared, {local} changes read by themselves, {whole} full reads)");
    }

    // What the rollouts of a few conversations leave in the ledger: responses, counters, what became known about them
    // later, and copies of a response in another conversation.
    private sealed class Rollouts(World world, Random random) : IAsyncDisposable
    {
        private sealed class Talk(CodexResponseLedgerTracker tracker, int number, bool loose)
        {
            public CodexResponseLedgerTracker Tracker { get; set; } = tracker;
            public int Number { get; } = number;
            public bool Loose { get; } = loose;
            public List<string> Responses { get; } = [];
            public List<(DateTimeOffset At, long Line)> Counts { get; } = [];
            public long Line, Total, Ordinal;
            public int Turns;
        }

        private readonly List<Talk> _talks = [];
        private readonly SqliteConnection _file = new($"Data Source={world.Ledger};Pooling=False"), _copy = new("Data Source=:memory:");
        private int _next;
        public DateTimeOffset Now { get; private set; } = new(2026, 10, 30, 10, 0, 0, TimeSpan.Zero);
        public string Last { get; private set; } = "";

        // Once everything that creates a table has run, an older copy has all of them.
        public async Task StartAsync()
        {
            await _file.OpenAsync();
            await _copy.OpenAsync();
            while (_talks.Count < 4) Begin();
            await RespondAsync(_talks[0]);
            await ModelAsync(_talks[0]);
            _file.BackupDatabase(_copy);
        }

        public async ValueTask DisposeAsync()
        {
            await _file.DisposeAsync();
            await _copy.DisposeAsync();
        }

        // A new conversation, or an earlier one that goes on in another file.
        private Talk Begin(Talk? again = null)
        {
            var n = _talks.Count + 1;
            var (owner, loose) = (again?.Tracker.OwnerSessionId ?? $"{n:D8}-1111-4111-8111-111111111111", random.Next(3) == 0);
            _talks.Add(new(loose ? Loose($"loose-{n}.jsonl", owner) : new(Path.Combine(world.Sources.CodexSessionsRoot, $"rollout-2026-10-30T10-{n / 60:D2}-{n % 60:D2}-{owner}.jsonl")), n, loose));
            return _talks[^1];
        }

        // A file whose name tells no conversation belongs to the one its first line names.
        private CodexResponseLedgerTracker Loose(string name, string owner)
        {
            var file = new CodexResponseLedgerTracker(Path.Combine(world.Sources.CodexSessionsRoot, name));
            file.ProcessLine(JsonSerializer.Serialize(new { timestamp = Now, type = "session_meta", payload = new { id = owner, timestamp = Now, cwd = "/made-up", model_provider = "openai" } }), 0, new());
            Check(file.OwnerSessionId == owner, $"The file belongs to {file.OwnerSessionId}, and its first line names {owner}.");
            return file;
        }

        public async Task ChangeAsync()
        {
            Now += random.Next(14) switch { 0 => TimeSpan.FromHours(random.Next(4, 60)), < 5 => TimeSpan.FromMinutes(random.Next(1, 90)), _ => TimeSpan.FromSeconds(random.Next(0, 9)) };
            // Mostly one conversation is at work. Now and then another one begins.
            var talk = random.Next(10) == 0 ? Begin(random.Next(4) == 0 ? Pick(_talks) : null) : _talks[random.Next(2) == 0 ? 0 : random.Next(_talks.Count)];
            var what = random.Next(102);
            Last = what switch
            {
                < 38 => "a response", < 48 => "a turn that names its model", < 56 => "a copy in another conversation", < 60 => "a compaction",
                < 64 => "a pair", < 84 => "a count", < 88 => "a count by itself", < 94 => "a model", < 95 => "VACUUM", < 97 => "a copy is taken", < 100 => "the copy is put back", _ => "a file is another conversation's"
            };
            switch (what)
            {
                case < 38: await RespondAsync(talk); break;
                case < 48: await StoreAsync(talk, batch => batch.TurnContexts.Add(Context(talk))); break;
                case < 56: await CopyAsync(talk); break;
                case < 60:
                    if (talk.Responses.Count > 0)
                        await StoreAsync(talk, batch => batch.Compactions.Add(new("openai", Pick(talk.Responses), talk.Tracker.OwnerSessionId, "compacted", At(), talk.Tracker.SourcePath, ++talk.Line)));
                    break;
                case < 64: if (talk.Responses.Count > 0 && talk.Counts.Count > 0) await StoreAsync(talk, batch => batch.Pairs.Add(Pair(talk))); break;
                case < 84: await CountAsync(talk, together: true); break;
                case < 88: await CountAsync(talk, together: false); break;
                case < 94: await ModelAsync(talk); break;
                case < 95: await ExecuteAsync("VACUUM;"); break;
                case < 97: _file.BackupDatabase(_copy); break;
                case < 100: _copy.BackupDatabase(_file); break;
                default: await MoveAsync(); break;
            }
        }

        private T Pick<T>(IReadOnlyList<T> all) => all[random.Next(all.Count)];
        // Late ones come from a backfill or from a computer that was offline, early ones from a clock that is ahead.
        private DateTimeOffset At() => random.Next(40) switch
        {
            0 => Now.AddMinutes(random.Next(1, 60 * 72)), < 7 => Now.AddMinutes(-random.Next(0, 60 * 24 * 60)), _ => Now.AddSeconds(-random.Next(0, 500))
        };
        private string? Model() => random.Next(4) switch { 0 => null, 1 => "gpt-6.2-sol", _ => "gpt-6.3-astra" };
        private string Turn(Talk talk) => $"turn-{talk.Number}-{(talk.Turns == 0 || random.Next(3) == 0 ? ++talk.Turns : random.Next(1, talk.Turns + 1))}";
        private CodexResponseTurnContext Context(Talk talk) => new(Turn(talk), talk.Tracker.OwnerSessionId, Model(), null, At(), talk.Tracker.SourcePath, ++talk.Line);
        private CodexResponseTokenPair Pair(Talk talk)
        {
            var (at, line) = Pick(talk.Counts);
            var from = random.Next(6) == 0 && Pick(_talks) is { Responses.Count: > 0 } other ? other : talk;
            return new("openai", Pick(from.Responses), talk.Tracker.OwnerSessionId, at, line, talk.Tracker.SourcePath);
        }

        private CodexResponseLedgerEntry Response(Talk talk, string id)
        {
            var (at, input, output) = (At(), random.Next(0, 90_000), random.Next(0, 900));
            talk.Tracker.Stats.FirstRecordAt ??= at;
            talk.Tracker.Stats.RecordsSeen++;
            // Hardly ever a name is written in capitals. From then on nothing can be read by conversation.
            var session = random.Next(150) == 0 ? talk.Tracker.OwnerSessionId.ToUpperInvariant() : talk.Tracker.OwnerSessionId;
            return new("openai", "print-" + random.Next(1000), id, session, null, random.Next(5) == 0 ? null : Turn(talk), null, at, talk.Tracker.SourcePath, ++talk.Line,
                talk.Line * 100, new(input, 0, 0, output, 0, input + output), Model(), Model(), null, "root", null, null, null);
        }

        private Task RespondAsync(Talk talk) => StoreAsync(talk, batch =>
        {
            for (var n = random.Next(1, 4); n > 0; n--)
            {
                var id = "response-" + ++_next;
                batch.Responses.Add(Response(talk, id));
                talk.Responses.Add(id);
            }
            if (random.Next(3) == 0) batch.TurnContexts.Add(Context(talk));
            if (random.Next(3) == 0 && talk.Counts.Count > 0) batch.Pairs.Add(Pair(talk));
        });

        // The same response with other content. The ledger counts one of the two, and that may be the later one.
        private async Task CopyAsync(Talk talk)
        {
            var from = Pick(_talks);
            if (from.Responses.Count == 0) return;
            var id = Pick(from.Responses);
            await StoreAsync(talk, batch => batch.Responses.Add(Response(talk, id)));
            if (from != talk) talk.Responses.Add(id);
        }

        // A file is read from the start again, and its first line names another conversation.
        private Task MoveAsync()
        {
            if (_talks.Where(one => one.Loose).ToArray() is not { Length: > 0 } files) return Task.CompletedTask;
            var talk = Pick(files);
            (talk.Tracker, talk.Line) = (Loose(Path.GetFileName(talk.Tracker.SourcePath), Pick(_talks).Tracker.OwnerSessionId), 0);
            return random.Next(3) == 0 ? StoreAsync(talk, _ => { }) : RespondAsync(talk);
        }

        private async Task StoreAsync(Talk talk, Action<CodexResponseLedgerBatch> fill)
        {
            var batch = new CodexResponseLedgerBatch();
            fill(batch);
            talk.Tracker.ProcessedOffset = talk.Line * 100 + 100;
            await world.Repository.ApplyCodexResponseLedgerBatchAsync(talk.Tracker, batch, talk.Tracker.ProcessedOffset, Now.UtcDateTime, completed: true);
        }

        private async Task CountAsync(Talk talk, bool together)
        {
            var samples = new List<TokenSample>();
            for (var n = together ? random.Next(1, 4) : 1; n > 0; n--)
            {
                var (at, amount, id) = (At(), random.Next(1, 50_000), "count-" + ++_next);
                // Now and then the counter has moved on without a line for it.
                talk.Total += amount + (random.Next(8) == 0 ? random.Next(1, 900) : 0);
                var start = random.Next(12) == 0;
                samples.Add(new(id, "codex", talk.Tracker.OwnerSessionId, at, new(talk.Total, 0, 0, 0, 0, talk.Total), start ? null : new(amount, 0, 0, 0, 0, amount), start,
                    ProvenanceGrade.LocalExact) { LogicalEventKey = id, TokenOrdinal = talk.Ordinal++, SemanticFingerprint = id });
                talk.Counts.Add((at, ++talk.Line));
            }
            var (file, offset) = (talk.Tracker.SourcePath, talk.Line * 100);
            if (together) await world.Repository.CommitCollectorTokenBatchAsync(samples, new(file, offset, offset, Now, null, Now), new("codex", file, offset, "batch-" + _next, Now));
            else await world.Repository.InsertTokenSampleWithOutcomeAsync(samples[0]);
        }

        private Task ModelAsync(Talk talk)
        {
            CodexServiceTierEvent Of(Talk one) => new(one.Tracker.OwnerSessionId, At(), random.Next(2) == 0 ? "" : "priority", Model());
            return world.Repository.RecordCodexServiceTiersAsync(talk.Tracker.SourcePath, 0, talk.Line * 100, random.Next(5) == 0 ? [Of(talk), Of(Pick(_talks))] : [Of(talk)]);
        }

        private async Task ExecuteAsync(string sql)
        {
            await using var command = _file.CreateCommand();
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync();
        }
    }
}
