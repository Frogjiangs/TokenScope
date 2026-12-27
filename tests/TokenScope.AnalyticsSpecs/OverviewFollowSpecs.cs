using System.Reflection;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Analytics;
using TokenScope.Core.ClaudeCode;
using TokenScope.Core.Collectors;
using TokenScope.Core.Configuration;
using TokenScope.Core.Domain;
using TokenScope.Core.Hosting;
using TokenScope.Core.Ingestion;
using TokenScope.Core.Monitoring;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;
using TokenScope.Core.T3Code;

/// <summary>
/// The overview follows its ledger closely while that is cheap, and whoever comes back to the page is
/// shown what was already written, not what had been recorded by then.
/// </summary>
internal static class OverviewFollowSpecs
{
    private static readonly OverviewQuery Utc = new("bootstrap", TimeZoneInfo.Utc);
    private static readonly OverviewRebuildPacing Pacing = new(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(60),
        TimeSpan.FromSeconds(20), TimeSpan.FromMinutes(3)) { ViewedLeast = TimeSpan.FromSeconds(0.9), IdleLeast = TimeSpan.FromSeconds(3.9) };
    private static readonly DateTimeOffset Start = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Cheap = TimeSpan.FromMilliseconds(50);

    private sealed class Clock : TimeProvider
    {
        private long _ticks = Start.UtcTicks;
        public DateTimeOffset At { get => new(Volatile.Read(ref _ticks), TimeSpan.Zero); set => Volatile.Write(ref _ticks, value.UtcTicks); }
        public override DateTimeOffset GetUtcNow() => At;
    }

    // A service past its start, whose reads cost the given time.
    private sealed class World : IDisposable
    {
        private readonly CancellationTokenSource _stop = new(TimeSpan.FromSeconds(30));
        private int _reads;
        public Clock Clock { get; } = new();
        public SnapshotRevisionTracker Tracker { get; } = new("follow");
        public OverviewSnapshotService Service { get; }
        public int Reads => Volatile.Read(ref _reads);
        public DateTimeOffset? Expires { get; set; }

        public World(TimeSpan cost, params OverviewSource[] sources) : this(cost, TimeSpan.FromMilliseconds(300), sources) { }

        public World(TimeSpan cost, TimeSpan firstWait, params OverviewSource[] sources)
        {
            Service = new(Tracker, (query, at, _) =>
            {
                Interlocked.Increment(ref _reads);
                Pass(cost.TotalSeconds);
                var quota = new OverviewQuota([new OverviewBalance("openai", "current", null, "primary", "gpt-6.3-astra", at, at.AddMinutes(5),
                    50, 50, 1000, 500, [], "active", "full", Expires, [])], []);
                return Task.FromResult(new OverviewRead(OverviewUsageProjector.Build(query, at, OverviewLedger.Missing, OverviewLedger.Missing,
                    OverviewT3.Missing, quota), new(null, null, null, null)));
            }, _stop.Token, Clock, pacing: Pacing, sources: sources) { FirstWait = firstWait };
            Clock.At = Start.AddMinutes(4);
        }

        // Nobody has looked yet, but the first snapshot is there.
        public async Task<World> ReadyAsync()
        {
            Service.Prewarm(Utc);
            await QuietAsync();
            return this;
        }

        public async Task QuietAsync()
        {
            while (Service.Rebuilding(Utc)) await Task.Delay(1, _stop.Token);
        }

        public void Pass(double seconds) => Clock.At = Clock.At.AddSeconds(seconds);

        public Task<OverviewSnapshot> HeldAsync(OverviewSnapshot shown) => Service.AfterPendingAsync(Utc,
            $"{shown.Fence.BootId}/{shown.Fence.ScopeEpoch}/{shown.SnapshotSeq}", _stop.Token);

        public void Dispose() => _stop.Dispose();
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static void Check(bool pass, string message)
    {
        if (!pass) throw new InvalidOperationException(message);
    }

    // A change and a look every second, as the host does it. How old is the oldest thing anybody could have been shown?
    public static async Task CheapRebuildsKeepUpAsync()
    {
        foreach (var (cost, viewed, oldest, most) in new[]
        {
            (0.05, true, 1.0, 61), (0.05, false, 4.0, 16),
            // Never more of the time than its share, and never less often than the fixed intervals.
            (0.4, true, 4.5, 18), (0.4, false, 21.0, 4), (2.0, true, 10.5, 7), (2.0, false, 62.0, 2)
        })
        {
            using var world = new World(TimeSpan.FromSeconds(cost));
            world.Service.Get(Utc, viewed);
            await world.QuietAsync();
            var (begin, before, age) = (world.Clock.At, world.Reads, TimeSpan.Zero);
            for (var second = 1; second <= 120; second++)
            {
                if (world.Clock.At < begin.AddSeconds(second)) world.Clock.At = begin.AddSeconds(second);
                world.Tracker.Advance(SnapshotSource.Codex);
                world.Service.Prewarm(Utc);
                await world.QuietAsync();
                if (viewed && second % 15 == 0) { world.Service.Get(Utc); await world.QuietAsync(); }
                if (world.Clock.At - world.Service.Get(Utc, viewer: false).AsOf is var now && now > age) age = now;
                await world.QuietAsync();
            }
            var reads = (world.Reads - before) / 2;
            var what = $"{cost} s a rebuild, {(viewed ? "someone" : "nobody")} looking: up to {age.TotalSeconds:F1} s old, {reads} rebuilds a minute";
            Check(age.TotalSeconds <= oldest && reads <= most, what + ".");
            Console.WriteLine("  " + what);
        }
        Console.WriteLine("PASS a cheap overview follows every change and a dear one keeps to its share");
    }

    public static async Task ReturningPageIsShownWhatWasWrittenAsync()
    {
        var (unread, rounds, release) = (false, 0, Signal());
        World? world = null;
        using var it = world = await new World(Cheap, new OverviewSource(() => Volatile.Read(ref unread), async _ =>
        {
            Interlocked.Increment(ref rounds);
            await release.Task;
            Volatile.Write(ref unread, false);
            world!.Tracker.Advance(SnapshotSource.Claude);
        })).ReadyAsync();
        // Something was written a moment ago, and the source has not even noticed.
        world.Pass(3);
        var first = world.Service.Get(Utc);
        Check(first is { RefreshPending: true, RefreshState: "refreshing" } && world.Reads == 1,
            "The first answer waited, or did not say that more is coming.");
        var held = world.HeldAsync(first);
        await Task.Delay(30);
        Check(!held.IsCompleted && world.Reads == 1, "The ledger was read before the source had recorded its news.");
        release.SetResult();
        var second = await held;
        Check(second is { RefreshPending: false, RefreshState: "ready" } && second.Fence == world.Tracker.Capture() && second.Fence != first.Fence
            && world.Reads == 2 && rounds == 1, $"The promised packet is not the current one after {world.Reads} reads and {rounds} rounds.");
        // The page stays. Asking again costs nothing while no source has noticed anything.
        world.Pass(15);
        Check(!world.Service.Get(Utc).RefreshPending && rounds == 1, "A page that stays had the sources read without a reason.");
        world.Pass(15);
        Volatile.Write(ref unread, true);
        var third = world.Service.Get(Utc);
        var fourth = await world.HeldAsync(third);
        Check(third.RefreshPending && !fourth.RefreshPending && rounds == 2 && world.Reads == 3 && fourth.Fence == world.Tracker.Capture(),
            "What the source had noticed was not waited for.");
        // However much there is all the time, a request that only collects what was promised begins no other round.
        world.Pass(5);
        Volatile.Write(ref unread, true);
        await world.HeldAsync(first);
        await world.HeldAsync(fourth);
        await world.QuietAsync();
        Check(rounds == 2 && world.Reads == 3, "A follow-up request began another round.");
        Console.WriteLine("PASS a returning page gets what was written before it came");
    }

    public static async Task NothingNewReadsNothingAsync()
    {
        var rounds = 0;
        using var world = await new World(Cheap, new OverviewSource(() => true, _ => { Interlocked.Increment(ref rounds); return Task.CompletedTask; }),
            new OverviewSource(() => false, _ => throw new IOException("fixture"))).ReadyAsync();
        var known = world.Service.Get(Utc, viewer: false);
        for (var n = 1; n <= 3; n++)
        {
            world.Pass(15);
            var first = world.Service.Get(Utc);
            var second = await world.HeldAsync(first);
            await world.QuietAsync();
            Check(first.RefreshPending && second is { RefreshPending: false, RefreshState: "ready" } && second.AsOf == known.AsOf
                && ReferenceEquals(second.Data, known.Data) && rounds == n && world.Reads == 1, $"Look {n} read the ledger again without news ({world.Reads} reads).");
        }
        // The periods of a snapshot end with the moment it was made, so it is made again every minute.
        world.Clock.At = known.AsOf.AddSeconds(61);
        await world.HeldAsync(world.Service.Get(Utc));
        await world.QuietAsync();
        Check(world.Reads == 2 && world.Service.Get(Utc, viewer: false).AsOf >= known.AsOf.AddSeconds(61), "A minute-old snapshot was declared current.");
        Console.WriteLine("PASS a page that finds nothing new costs no read");
    }

    public static async Task SlowSourceIsNotWaitedForAsync()
    {
        var release = Signal();
        World? world = null;
        using var it = world = await new World(Cheap,
            new OverviewSource(() => false, _ => { world!.Tracker.Advance(SnapshotSource.Codex); return Task.CompletedTask; }),
            new OverviewSource(() => false, async _ => { await release.Task; world!.Tracker.Advance(SnapshotSource.T3); })).ReadyAsync();
        world.Pass(30);
        var began = Environment.TickCount64;
        var second = await world.HeldAsync(world.Service.Get(Utc));
        var took = Environment.TickCount64 - began;
        Check(second is { RefreshPending: true, RefreshState: "refreshing", Fence.InputRevisions: { Codex: 1, T3: 0 } } && took < 2_000,
            $"The quick source was held back by the slow one ({took} ms).");
        // While the slow one is still busy, what comes from others is shown at the pace of a page that asks.
        var third = world.HeldAsync(second);
        world.Tracker.Advance(SnapshotSource.Ag);
        var others = await third;
        Check(others is { RefreshPending: true, RefreshState: "refreshing", Fence.InputRevisions: { Codex: 1, T3: 0, Ag: 1 } } && world.Reads == 3,
            $"News of another source waited for the slow one ({others.Fence.InputRevisions}, {world.Reads} reads).");
        var fourth = world.HeldAsync(others);
        release.SetResult();
        Check(await fourth is { RefreshPending: false, RefreshState: "ready", Fence.InputRevisions: { Codex: 1, T3: 1, Ag: 1 } } && world.Reads == 4,
            $"The slow source did not follow ({world.Reads} reads).");
        await world.QuietAsync();

        // One that never answers is given up, and what is there by then is the answer.
        using var hanging = await new World(Cheap, new OverviewSource(() => false, _ => Signal().Task)).ReadyAsync();
        hanging.Pass(30);
        began = Environment.TickCount64;
        var last = hanging.Service.Get(Utc);
        while (last.RefreshPending && Environment.TickCount64 - began < 9_000) last = await hanging.HeldAsync(last);
        var gaveUp = Environment.TickCount64 - began;
        Check(last is { RefreshPending: false, RefreshState: "ready" } && gaveUp is > 4_000 and < 8_000, $"A source that never answers kept the page waiting ({last.RefreshState} after {gaveUp} ms).");

        // The very first packet does not wait at all.
        var rounds = 0;
        using var starting = new World(Cheap, new OverviewSource(() => true, _ => { Interlocked.Increment(ref rounds); return Signal().Task; }));
        var ready = await starting.HeldAsync(starting.Service.Get(Utc));
        Check(ready is { RefreshPending: false, RefreshState: "ready" } && rounds == 0, "The first packet waited for a source.");
        Console.WriteLine($"PASS a slow source does not hold back the others ({took} ms)");
    }

    // What the ledger has already is shown before the sources are through, however long they may take.
    public static async Task LedgerNewsComesFirstAsync()
    {
        var release = Signal();
        World? world = null;
        using var it = world = await new World(Cheap, TimeSpan.FromSeconds(20), new OverviewSource(() => false, async _ =>
        {
            await release.Task;
            world!.Tracker.Advance(SnapshotSource.T3);
        })).ReadyAsync();
        world.Pass(30);
        world.Tracker.Advance(SnapshotSource.Codex);
        var second = await world.HeldAsync(world.Service.Get(Utc));
        Check(second is { RefreshPending: true, RefreshState: "refreshing", Fence.InputRevisions: { Codex: 1, T3: 0 } } && world.Reads == 2,
            $"What was in the ledger waited for the source ({second.Fence.InputRevisions}, {world.Reads} reads).");
        var third = world.HeldAsync(second);
        release.SetResult();
        Check(await third is { RefreshPending: false, RefreshState: "ready", Fence.InputRevisions: { Codex: 1, T3: 1 } } && world.Reads == 3,
            $"What the source had did not follow ({world.Reads} reads).");
        Console.WriteLine("PASS what the ledger has comes before what the sources still have");
    }

    // A page from before the follow-up request asks again half a second after a pending packet, for as long as it gets one.
    public static async Task OlderPageIsNotKeptAskingAsync()
    {
        World? world = null;
        using var it = world = await new World(Cheap, new OverviewSource(() => true, _ =>
        {
            world!.Tracker.Advance(SnapshotSource.Codex);
            return Task.CompletedTask;
        })).ReadyAsync();
        world.Pass(30);
        var (shown, asked) = (world.Service.Get(Utc), 1);
        for (; shown.RefreshPending && asked < 10; asked++)
        {
            await world.QuietAsync();
            world.Pass(0.5);
            shown = world.Service.Get(Utc);
        }
        Check(asked == 2 && !shown.RefreshPending && shown.Fence == world.Tracker.Capture() && world.Reads == 2,
            $"A page without the follow-up header asked {asked} times for {world.Reads - 1} rebuilds.");
        Console.WriteLine("PASS an older page is not kept asking");
    }

    public static async Task ReturningPageIsNotPacedAsync()
    {
        using var world = await new World(TimeSpan.FromSeconds(2)).ReadyAsync();
        world.Service.Get(Utc);
        await world.QuietAsync();
        world.Pass(1);
        world.Tracker.Advance(SnapshotSource.Codex);
        Check(!world.Service.Get(Utc).RefreshPending && world.Reads == 1, "A dear overview was rebuilt again for a page that stays.");
        world.Pass(25);
        world.Service.Prewarm(Utc, displayChanged: true);
        await world.QuietAsync();
        Check(world.Reads == 2, "The snapshot from the time without a page is missing.");
        world.Pass(1);
        world.Tracker.Advance(SnapshotSource.Codex);
        var first = world.Service.Get(Utc);
        var second = await world.HeldAsync(first);
        Check(first.RefreshPending && second is { RefreshPending: false } && second.Fence == world.Tracker.Capture() && world.Reads == 3,
            "Whoever came back had to wait for the next turn of a dear overview.");
        Console.WriteLine("PASS a returning page is not paced");
    }

    // An expired balance is withdrawn at once. That nothing else is new does not bring it back.
    public static async Task WithdrawnBalanceIsReadAgainAsync()
    {
        var release = Signal();
        using var world = new World(TimeSpan.Zero, new OverviewSource(() => true, _ => release.Task));
        world.Expires = world.Clock.At.AddSeconds(10);
        await world.ReadyAsync();
        world.Expires = world.Clock.At.AddMinutes(5);
        world.Pass(5);
        var first = world.Service.Get(Utc);
        // Runs out while the source is being read.
        world.Pass(6);
        var withdrawn = world.Service.Get(Utc, viewer: false);
        Check(withdrawn.Data.Views.Openai.Balances[0].State == "expired", "The balance outlived its time.");
        release.SetResult();
        await world.QuietAsync();
        var last = world.Service.Get(Utc, viewer: false);
        Check(first.RefreshPending && last is { RefreshPending: false, RefreshState: "ready" } && last.Data.Views.Openai.Balances[0].UsedPercent == 50 && world.Reads == 2,
            $"A withdrawn balance was declared current ({world.Reads} reads, {last.Data.Views.Openai.Balances[0].State}).");
        Console.WriteLine("PASS a withdrawn balance is read again");
    }

    // The real service and real files. The file watcher is off, so nothing but asking the source finds the new line.
    public static async Task ServiceAsksCodexAndT3Async()
    {
        var root = Directory.CreateTempSubdirectory("tokenscope-return-").FullName;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            var fixture = FixtureSources.Open(root);
            Directory.CreateDirectory(fixture.CodexSessionsRoot);
            using var t3 = new T3TurnFollowSpecs.FakeT3(fixture.T3Home);
            t3.CompletedTurn("antigravity", 40, 2, DateTimeOffset.UtcNow.AddMinutes(-20));
            var rollout = Path.Combine(fixture.CodexSessionsRoot, "rollout-019f2222-2222-7222-8222-222222222222.jsonl");
            // What a session had counted before the service first saw it is where counting begins, not usage.
            await File.WriteAllLinesAsync(rollout, [Meta(), Tokens(40, 40, -11)], timeout.Token);
            var repository = new TelemetryRepository(Path.Combine(root, "codex.db"));
            await repository.InitializeAsync();
            await using (var collector = new CodexCollector(new CodexCollectorOptions
                { SessionsRoot = fixture.CodexSessionsRoot, CaptureMessageContent = false, EnableFileSystemWatcher = false },
                new TelemetryIngestor(new CodexEventParser(), repository), repository))
            await using (var host = new LocalDashboardHost(repository, collector, new SettingsStore(Path.Combine(root, "settings.json")),
                new CodexProcessMonitor(), Directory.CreateDirectory(Path.Combine(root, "web")).FullName,
                sessionTitleIndex: new CodexSessionTitleIndex(repository, fixture.CodexSessionIndex)))
            {
                host.AttachFixtureSources(fixture);
                // Attached like this, T3 is always read in full. Given its folder, the service follows the log.
                typeof(LocalDashboardHost).GetField("_t3CodeAnalytics", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .SetValue(host, new T3CodeAnalyticsService([t3.Home]));
                await collector.StartAsync(timeout.Token);
                await host.StartAsync();
                var local = new OverviewQuery("bootstrap", OverviewQuery.LocalZone());
                var service = (OverviewSnapshotService)typeof(LocalDashboardHost)
                    .GetField("_overviewSnapshots", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(host)!;
                using var client = new HttpClient { BaseAddress = new Uri(host.BaseUri!, "api/v1/overview/") };
                client.DefaultRequestHeaders.Add("X-TokenScope-Token", host.GetDashboardUri().Fragment["#token=".Length..]);
                async Task<byte[]> Send(string header, string? value)
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, "bootstrap?tz=" + Uri.EscapeDataString(local.Zone.Id));
                    if (value is not null) request.Headers.Add(header, value);
                    using var response = await client.SendAsync(request, timeout.Token);
                    response.EnsureSuccessStatusCode();
                    return await response.Content.ReadAsByteArrayAsync(timeout.Token);
                }
                async Task<JsonElement> Get(string? after = null)
                {
                    using var json = JsonDocument.Parse(await Send("X-TokenScope-After", after));
                    return json.RootElement.Clone();
                }
                static long? All(JsonElement packet, string view) => packet.GetProperty("views").GetProperty(view).GetProperty("usage").EnumerateArray()
                    .Single(period => period.GetProperty("period").GetString() == "all").GetProperty("exact") is { ValueKind: JsonValueKind.Number } exact ? exact.GetInt64() : null;
                static string Receipt(JsonElement packet) => string.Join('/', packet.GetProperty("bootId").GetString(),
                    packet.GetProperty("scopeEpoch").GetInt64(), packet.GetProperty("snapshotSeq").GetInt64());

                // The service has its snapshot ready before anybody asks. Reading it like this does not count as a look.
                async Task SettledAsync(long openai, long google)
                {
                    var waiting = Environment.TickCount64;
                    while (true)
                    {
                        var ready = service.Get(local, viewer: false);
                        long? Known(OverviewPanel panel) => panel.Usage.Single(p => p.Period == "all").Exact;
                        var known = (Known(ready.Data.Views.Openai), Known(ready.Data.Views.Google));
                        if (ready.RefreshState == "ready" && ready.Fence == host._snapshotRevisions.Capture() && known == (openai, google)) return;
                        Check(Environment.TickCount64 - waiting < 30_000, $"The service did not settle: {ready.RefreshState}, OpenAI and Google {known} instead of {(openai, google)}.");
                        await Task.Delay(20, timeout.Token);
                    }
                }
                await SettledAsync(0, 42);
                await File.AppendAllLinesAsync(rollout, [Tokens(140, 100, -10)], timeout.Token);
                await collector.FlushForegroundChangesAsync(timeout.Token);
                await SettledAsync(100, 42);
                await File.AppendAllLinesAsync(rollout, [Tokens(290, 150, -1)], timeout.Token);
                t3.CompletedTurn("antigravity", 5, 1, DateTimeOffset.UtcNow.AddMinutes(-1));
                var began = Environment.TickCount64;
                var first = await Get();
                var (at, last, asked) = (Environment.TickCount64 - began, first, 1);
                for (; last.GetProperty("refreshPending").GetBoolean() && asked < 6; asked++) last = await Get(Receipt(last));
                var took = Environment.TickCount64 - began;
                Check(first.GetProperty("refreshPending").GetBoolean() && All(first, "openai") == 100 && All(first, "google") == 42,
                    $"The first answer: pending {first.GetProperty("refreshPending")}, OpenAI {All(first, "openai")}, Google {All(first, "google")}.");
                Check(All(last, "openai") == 250 && All(last, "google") == 48,
                    $"After {took} ms and {asked} requests: OpenAI {All(last, "openai")}, Google {All(last, "google")}.");
                Console.WriteLine($"PASS the service shows what Codex and T3 have just written (first answer {at} ms, current after {took} ms, {asked} requests)");
            }
            repository.ClearIdleConnectionPool();
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }

        static string Meta() => JsonSerializer.Serialize(new { timestamp = DateTimeOffset.UtcNow.AddMinutes(-12), type = "session_meta",
            payload = new { id = "019f2222-2222-7222-8222-222222222222", cwd = @"C:\fixture" } });
        static string Tokens(int total, int last, int minutes)
        {
            object Usage(int tokens) => new { input_tokens = tokens, output_tokens = 0, total_tokens = tokens };
            return JsonSerializer.Serialize(new { timestamp = DateTimeOffset.UtcNow.AddMinutes(minutes), type = "event_msg", payload = new
                { type = "token_count", info = new { total_token_usage = Usage(total), last_token_usage = Usage(last), model_context_window = 10000 } } });
        }
    }
}
