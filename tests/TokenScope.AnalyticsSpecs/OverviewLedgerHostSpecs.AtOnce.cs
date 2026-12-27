using System.Data;
using System.Data.Common;
using System.Reflection;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Analytics;
using TokenScope.Core.Domain;
using TokenScope.Core.Hosting;
using TokenScope.Core.Ingestion;
using TokenScope.Core.Storage;

/// <summary>
/// The ledger is read while something is stored in it, or for two views at once. Coming back to the page has the last
/// lines of every conversation stored at that very moment, so this is when reads and commits meet most. Then as well
/// only the conversations concerned are read. Everything would take seconds after a year of usage.
/// </summary>
internal static partial class OverviewLedgerHostSpecs
{
    // Lets a test in at the two moments of a commit that nobody else notices.
    private sealed class Watched(DbTransaction inner, Func<Task>? before, Func<Task>? after) : DbTransaction
    {
        public override IsolationLevel IsolationLevel => inner.IsolationLevel;
        protected override DbConnection? DbConnection => inner.Connection;
        public override void Commit() => throw new NotSupportedException();
        public override void Rollback() => inner.Rollback();

        public override async Task CommitAsync(CancellationToken token = default)
        {
            if (before is not null) await before();
            await inner.CommitAsync(token);
            if (after is not null) await after();
        }
    }

    private static Func<DateTimeOffset, CancellationToken, Task<OverviewLedger>> Reader(World world) => typeof(LocalDashboardHost)
        .GetMethod("ReadCachedCodexLedgerAsync", BindingFlags.NonPublic | BindingFlags.Instance)!.CreateDelegate<Func<DateTimeOffset, CancellationToken, Task<OverviewLedger>>>(world.Host);

    private static long Count(World world, string what) =>
        world.Repository.CollectorMetrics!.Snapshot().Operations.SingleOrDefault(o => o.Operation == "overview.usage.codex." + what)?.Count ?? 0;

    public static async Task CommitUnderWayAsync()
    {
        await using var world = await World.CreateAsync();
        var (repository, read) = (world.Repository, Reader(world));
        var commit = typeof(TelemetryRepository).GetMethods(BindingFlags.NonPublic | BindingFlags.Instance)
            .Single(method => method.Name == "CommitOverviewAsync" && method.GetParameters()[^1].ParameterType == typeof(IReadOnlyCollection<string>));

        // The responses of one conversation become those of another, as with a copy that counts instead of the first one.
        async Task MoveAsync(string from, string to, string[] names, Func<Task>? before = null, Func<Task>? after = null)
        {
            await using var db = new SqliteConnection($"Data Source={world.Ledger};Pooling=False");
            await db.OpenAsync();
            await using var transaction = (SqliteTransaction)await db.BeginTransactionAsync();
            await using var command = db.CreateCommand();
            (command.Transaction, command.CommandText) = (transaction, "UPDATE token_samples SET session_id = $to WHERE session_id = $from;");
            command.Parameters.AddWithValue("$from", from);
            command.Parameters.AddWithValue("$to", to);
            Check(await command.ExecuteNonQueryAsync() > 0, $"The conversation {from} has no response that could move.");
            await (Task)commit.Invoke(repository, [new Watched(transaction, before, after), true, CancellationToken.None, names])!;
        }
        static string Say(OverviewLedger ledger) => string.Join(" ", ledger.Rows.GroupBy(row => row.Session).Select(rows => $"{rows.Key}:{rows.Count()}").Order(StringComparer.Ordinal));
        async Task<OverviewLedger> Is(string when, string expected, bool whole = false)
        {
            var (all, some) = (Count(world, "read"), Count(world, "sessions"));
            var kept = await read(world.Now, default);
            (all, some) = (Count(world, "read") - all, Count(world, "sessions") - some);
            var full = await repository.ReadOverviewCodexForCacheAsync(world.Now, default);
            Check(Say(full) == expected && Say(kept) == expected, $"{when}: the overview has {Say(kept)}, the ledger {Say(full)}, and it should be {expected}.");
            Check((all, some) == (whole ? (1, 0) : (0, 1)), $"{when}: everything was read {all} times, and {some} times what has changed.");
            return kept;
        }

        foreach (var name in new[] { "a", "b", "c" }) await world.UseAsync(name);
        await Is("the first read", "a:1 b:1 c:1", whole: true);
        await world.UseAsync("c2", "c");
        await MoveAsync("a", "b", ["a", "b"], before: () => Is("about to be stored", "a:1 b:1 c:2"));
        await Is("stored", "b:2 c:2");
        await world.UseAsync("c3", "c");
        await MoveAsync("b", "a", ["a", "b"], after: () => Is("stored, and nobody has been told", "a:2 c:3"));
        await Is("everybody has been told", "a:2 c:3");
        await world.UseAsync("c4", "c");
        await MoveAsync("a", "b", ["a", "b"], after: async () =>
        {
            await MoveAsync("c", "d", ["c", "d"], after: () => Is("two at once", "b:2 d:4"));
            await Is("one of the two is through", "b:2 d:4");
        });
        await Is("both are through", "b:2 d:4");

        // Nobody knows whose responses these are. Everything is read, but not any longer than that.
        await world.UseAsync("e");
        await MoveAsync("b", "a", [], after: () => Is("a change that names nobody", "a:2 d:4 e:1", whole: true));
        await Is("a change that named nobody", "a:2 d:4 e:1", whole: true);
        await world.UseAsync("e2", "e");
        await Is("the next change", "a:2 d:4 e:2");
        await world.UseAsync("e3", "e");
        try
        {
            await MoveAsync("a", "b", [], before: () => throw new IOException("Made up."));
            throw new InvalidOperationException("The commit was meant to fail.");
        }
        catch (IOException) { }
        var known = await Is("a commit that failed", "a:2 d:4 e:3");

        // More is stored between looking up what has changed and reading it: a little at first, then more than is remembered.
        var seen = repository.OverviewUsageRevision;
        await world.UseAsync("f");
        var then = repository.OverviewUsageRevision;
        await world.UseAsync("g");
        Check(repository.ChangedOverviewSessions(seen, then)?.SetEquals(["f"]) == true, "The next change took away what is known about this one.");
        async Task Late(string expected, bool whole)
        {
            var all = Count(world, "read");
            var late = await repository.ReadOverviewCodexAsync(world.Now, default, world.Now.AddDays(1), known, ["f"], then);
            Check(Say(late) == expected && Count(world, "read") - all == (whole ? 1 : 0), $"{Say(late)} instead of {expected} with {Count(world, "read") - all} reads of everything.");
        }
        await Late("a:2 d:4 e:3 f:1 g:1", whole: false);
        for (var n = 0; n < 8; n++) await MoveAsync(n % 2 == 0 ? "a" : "b", n % 2 == 0 ? "b" : "a", [.. Enumerable.Range(0, 32).Select(name => "other-" + name)]);
        Check(repository.ChangedOverviewSessions(seen, then) is null, "What has been written over is still taken for what has changed.");
        await Late("a:2 d:4 e:3 f:1 g:1", whole: true);

        // The database tells A from a, and the overview does not. Either by itself would stand for both.
        await Is("all of that", "a:2 d:4 e:3 f:1 g:1", whole: true);
        await world.UseAsync("e4", "e");
        await MoveAsync("d", "A", ["d", "A"], after: () => Is("a conversation in capitals", "a:6 e:4 f:1 g:1", whole: true));
        Console.WriteLine("PASS a commit under way is read by conversation");
    }

    // Two views are read at the same time, and the one that has looked at the clock first comes second.
    public static async Task ClockALittleBehindAsync()
    {
        await using var world = await World.CreateAsync();
        var (read, now, line, files) = (Reader(world), world.Now, 0, new Dictionary<int, CodexResponseLedgerTracker>());
        async Task RespondAsync(int conversation, DateTimeOffset at)
        {
            if (!files.TryGetValue(conversation, out var file))
                files.Add(conversation, file = new(Path.Combine(world.Sources.CodexSessionsRoot, $"rollout-2026-10-30T10-00-00-{conversation:D8}-1111-4111-8111-111111111111.jsonl")));
            file.Stats.FirstRecordAt ??= at;
            file.Stats.RecordsSeen++;
            file.ProcessedOffset = ++line * 100;
            var batch = new CodexResponseLedgerBatch();
            batch.Responses.Add(new("openai", "print-" + line, "response-" + line, file.OwnerSessionId, null, null, null, at, file.SourcePath, line, file.ProcessedOffset,
                new(100 + line, 0, 0, 0, 0, 100 + line), conversation % 2 == 0 ? "gpt-6.2-sol" : "gpt-6.3-astra", null, null, "root", null, null, null));
            await world.Repository.ApplyCodexResponseLedgerBatchAsync(file, batch, file.ProcessedOffset, now.UtcDateTime, completed: true);
        }
        async Task Is(string when, DateTimeOffset at, int all, int some)
        {
            var (before, then) = (Count(world, "read"), Count(world, "sessions"));
            var kept = await read(at, default);
            (before, then) = (Count(world, "read") - before, Count(world, "sessions") - then);
            Check((before, then) == (all, some), $"{when}: everything was read {before} times instead of {all}, and what has changed {then} times instead of {some}.");
            var full = await world.Repository.ReadOverviewCodexForCacheAsync(at, default);
            var query = new OverviewQuery("bootstrap", AnalyticsCalendar.Resolve("America/New_York"));
            OverviewQuota none = new([], []);
            Check(JsonSerializer.Serialize(new OverviewProjection().Build(query, at, kept, OverviewLedger.Missing, OverviewT3.Missing, none))
                == JsonSerializer.Serialize(ReferenceOverviewProjector.Build(query, at, full, OverviewLedger.Missing, OverviewT3.Missing, none)), $"{when}: the overview differs.");
        }

        // Two responses have just left the last 48 hours. For a clock that is a little behind, they are still inside.
        await RespondAsync(1, now.AddHours(-48).AddSeconds(-5));
        await RespondAsync(2, now.AddHours(-48).AddSeconds(-33));
        await RespondAsync(3, now.AddHours(-1));
        await Is("the first read", now, all: 1, some: 0);
        await Is("ten seconds behind", now.AddSeconds(-10), all: 0, some: 0);
        await RespondAsync(3, now.AddMinutes(-59));
        await Is("ten seconds behind with a new response", now.AddSeconds(-10), all: 0, some: 1);
        await RespondAsync(3, now.AddMinutes(-58));
        await Is("back in time with a new response", now, all: 0, some: 1);
        await RespondAsync(3, now.AddMinutes(-57));
        await Is("ten seconds behind once more", now.AddSeconds(-10), all: 0, some: 1);
        await Is("too far behind for what is kept", now.AddSeconds(-35), all: 1, some: 0);
        await Is("the clock has been put back", now.AddHours(-3), all: 1, some: 0);
        Console.WriteLine("PASS a clock a little behind reads what has changed and no more");
    }

    /// <summary>
    /// One writes and one reads, both as fast as they can. Whatever is read has every response once, in the conversation
    /// it belonged to at some moment since the read began, and nothing but the first read is one of everything.
    /// </summary>
    public static async Task ReadWhileWrittenAsync()
    {
        var (reads, stored, local) = (0L, 0L, 0L);
        await RandomSeeds.RunAsync("OpenAI ledger while it is written", 3, async seed =>
        {
            const int Changes = 200;
            await using var world = await World.CreateAsync();
            var (random, read) = (new Random(unchecked(seed * 15_485_863)), Reader(world));
            var files = Enumerable.Range(1, 5).Select(n => new CodexResponseLedgerTracker(Path.Combine(world.Sources.CodexSessionsRoot, $"rollout-2026-10-30T10-00-00-{n:D8}-1111-4111-8111-111111111111.jsonl"))).ToArray();
            // Which conversation has a response, by the copy that counts. The last copy that is stored, and the last one that may be.
            var (owners, copies, coming, line) = (new string[Changes, 27], new int[Changes], new int[Changes], 0);
            var (responses, written, seen) = (0, 0L, 0L);
            using var over = new CancellationTokenSource();

            // Mostly a new response. Else a copy of an earlier one, which counts instead of it and mostly is another conversation's.
            async Task StoreAsync()
            {
                var response = responses == 0 || random.Next(5) < 3 ? responses : random.Next(Math.Max(0, responses - 6), responses);
                var copy = response == responses ? 0 : copies[response] + 1;
                if (copy > 26) return;
                var file = files[random.Next(files.Length)];
                owners[response, copy] = file.OwnerSessionId!;
                Volatile.Write(ref coming[response], copy);
                var at = world.Now.AddMinutes(-90).AddSeconds(response);
                file.Stats.FirstRecordAt ??= at;
                file.Stats.RecordsSeen++;
                file.ProcessedOffset = ++line * 100;
                var (batch, tokens) = (new CodexResponseLedgerBatch(), (response + 1) * 100 + copy);
                batch.Responses.Add(new("openai", ((char)('z' - copy)).ToString(), "response-" + response, file.OwnerSessionId, null, null, null, at, file.SourcePath, line, file.ProcessedOffset,
                    new(tokens, 0, 0, 0, 0, tokens), "gpt-6.3-astra", null, null, "root", null, null, null));
                await world.Repository.ApplyCodexResponseLedgerBatchAsync(file, batch, file.ProcessedOffset, world.Now.UtcDateTime, completed: true);
                Volatile.Write(ref copies[response], copy);
                if (response == responses) Volatile.Write(ref responses, responses + 1);
                Interlocked.Increment(ref written);
            }
            async Task WriteAsync()
            {
                while (written < Changes)
                {
                    over.Token.ThrowIfCancellationRequested();
                    await StoreAsync();
                    // A reader that is asleep for longer than the ledger remembers would have to read everything.
                    while (written - Volatile.Read(ref seen) > 60) await Task.Delay(1, over.Token);
                }
            }
            async Task ReadAsync()
            {
                var (from, count) = (Volatile.Read(ref written), Volatile.Read(ref responses));
                var least = copies.ToArray();
                var ledger = await read(world.Now, default);
                Volatile.Write(ref seen, from);
                var found = new HashSet<int>();
                foreach (var row in ledger.Rows)
                {
                    var (response, copy) = ((int)(row.Tokens / 100) - 1, (int)(row.Tokens % 100));
                    Check(response >= 0 && response < Changes && copy < 27, $"seed {seed}: nobody has stored {row}.");
                    Check(found.Add(response), $"seed {seed}: response {response} is there twice after {from} changes.");
                    Check(copy <= Volatile.Read(ref coming[response]) && row.Session == owners[response, copy], $"seed {seed}: copy {copy} of response {response} is in {row.Session}.");
                    Check(copy >= least[response], $"seed {seed}: copy {copy} of response {response} still counts, and copy {least[response]} was stored before.");
                }
                Check(found.Count >= count && Enumerable.Range(0, found.Count).All(found.Contains), $"seed {seed}: {count} responses were stored, and {found.Count} are there.");
                Interlocked.Increment(ref reads);
            }

            // The first response of all brings the tables with it, and nobody trusts what was read from another shape.
            await StoreAsync();
            await ReadAsync();
            // On a thread of its own, and the reader lets go between two reads: there may be one processor for both.
            var writer = Task.Factory.StartNew(() => WriteAsync().GetAwaiter().GetResult(), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            try { for (; !writer.IsCompleted; Thread.Sleep(0)) await ReadAsync(); }
            finally
            {
                over.Cancel();
                await writer.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
            await writer;
            await ReadAsync();
            var (kept, full) = (await read(world.Now, default), await world.Repository.ReadOverviewCodexForCacheAsync(world.Now, default));
            Check(kept.Rows.Select(row => row.ToString()).Order(StringComparer.Ordinal).SequenceEqual(full.Rows.Select(row => row.ToString()).Order(StringComparer.Ordinal)), $"seed {seed}: in the end the kept rows are not the ledger's.");
            Check(Count(world, "read") == 1, $"seed {seed}: everything was read {Count(world, "read")} times, and {Count(world, "sessions")} times what had changed.");
            Interlocked.Add(ref stored, written);
            Interlocked.Add(ref local, Count(world, "sessions"));
        });
        Console.WriteLine($"PASS the OpenAI ledger is read while it is written ({stored} changes, {reads} reads, {local} of them by conversation)");
    }
}
