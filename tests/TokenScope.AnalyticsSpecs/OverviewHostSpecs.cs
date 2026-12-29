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

/// <summary>
/// The overview in the running service, with made-up files for every provider: who is still signed in when an
/// account changes.
/// </summary>
internal static class OverviewHostSpecs
{
    private static void Check(bool pass, string message)
    {
        if (!pass) throw new InvalidOperationException(message);
    }

    private sealed class World : IAsyncDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("tokenscope-overview-host-");
        private readonly ClaudeQuotaSignalCollector _signals;
        private readonly CodexCollector _collector;
        private int _samples;
        public FixtureSources Sources { get; }
        public TelemetryRepository Repository { get; }
        public LocalDashboardHost Host { get; }
        public DateTimeOffset Now { get; } = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());

        private World()
        {
            Sources = FixtureSources.Open(_root.FullName);
            foreach (var folder in new[] { Sources.CodexSessionsRoot, Path.Combine(Sources.T3Home, "userdata"), Path.Combine(Sources.T3Home, "caches"), Path.Combine(_root.FullName, "web") })
                Directory.CreateDirectory(folder);
            Repository = new(Path.Combine(_root.FullName, "codex.db"));
            _signals = new(new ClaudeQuotaSignalStore(Path.Combine(_root.FullName, "claude.db")), new ClaudeQuotaSignalOptions { T3Homes = [Sources.T3Home] });
            _collector = new(new CodexCollectorOptions { SessionsRoot = Sources.CodexSessionsRoot, CaptureMessageContent = false, EnableFileSystemWatcher = false },
                new TelemetryIngestor(new CodexEventParser(), Repository), Repository);
            Host = new(Repository, _collector, new SettingsStore(Path.Combine(_root.FullName, "settings.json")), new CodexProcessMonitor(),
                Path.Combine(_root.FullName, "web"), sessionTitleIndex: new CodexSessionTitleIndex(Repository, Sources.CodexSessionIndex));
            Host.AttachFixtureSources(Sources);
            Host.AttachClaudeQuotaSignals(_signals);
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

        /// <summary>What T3 is set up with: instance, driver and, for Claude, the folder with its login.</summary>
        public void Instances(params (string Id, string Driver)[] instances) => File.WriteAllText(
            Path.Combine(Sources.T3Home, "userdata", "settings.json"), JsonSerializer.Serialize(new
            {
                providerInstances = instances.ToDictionary(i => i.Id, i => (object)new { driver = i.Driver, enabled = true,
                    config = i.Driver == "claudeAgent" ? new { homePath = Folder(i.Id) } : null })
            }));

        private string Folder(string instance) => Path.Combine(_root.FullName, "claude-" + instance.Split('-')[0]);

        public void Google(string instance, double used, int hoursAgo = 0) => File.WriteAllText(Path.Combine(Sources.T3Home, "caches", instance + ".json"),
            JsonSerializer.Serialize(new { driver = "antigravity", instanceId = instance, usageLimits = new { checkedAt = Now.AddHours(-hoursAgo), windows = new[]
                { new { id = "gemini-weekly", label = "Weekly", kind = "weekly", windowDurationMins = 10080, usedPercent = used, resetsAt = Now.AddDays(3) } } } }));

        /// <summary>Somebody is signed in at this instance, and their client has just seen this much used.</summary>
        public void SignIn(string instance, string who, string plan, double used, int minutesAgo)
        {
            var (at, folder) = (Now.AddMinutes(-minutesAgo), Directory.CreateDirectory(Folder(instance)).FullName);
            static string Id(string name) => new Guid(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(name))).ToString();
            File.WriteAllText(Path.Combine(folder, ".claude.json"), JsonSerializer.Serialize(new
            {
                oauthAccount = new { accountUuid = Id(who), organizationUuid = Id(who + "'s organization"), organizationType = plan,
                    organizationRateLimitTier = "fixture_tier", profileFetchedAt = at.AddSeconds(-30).ToUnixTimeMilliseconds() },
                cachedUsageUtilization = new { accountUuid = Id(who), fetchedAtMs = at.ToUnixTimeMilliseconds(), utilization = new { limits = new[]
                    { new { kind = "weekly_all", is_active = true, percent_precise = used, resets_at = Now.AddDays(4).ToString("O") } } } }
            }));
        }

        public Task ReadLoginsAsync() => _signals.RunOnceAsync();

        /// <summary>The app server answers for this account.</summary>
        public async Task OpenAiAsync(string account, double used, int secondsAgo)
        {
            var (at, reset) = (Now.AddSeconds(-secondsAgo), Now.AddDays(5));
            await Repository.InsertQuotaSampleAsync(EventKeyFactory.CreateCodexQuotaPoll(QuotaSources.CodexAppServerV2, "primary", reset, at), "codex", null, at,
                new("primary", used, 10080, reset, "pro", ProvenanceGrade.OfficialLive) { Source = QuotaSources.CodexAppServerV2, FetchedAt = at });
            var key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(account + used)))[..32];
            await Repository.InsertCodexRateLimitObservationsAsync([new CodexRateLimitObservation
            {
                SourceEventKey = key, EquivalenceKey = key, Source = CodexRateLimitObservationSources.CodexAppServer, CollectionItem = "rateLimitsByLimitId.codex",
                LimitId = "codex", PlanType = "pro", ObservedAt = at, ObservedAtRaw = at.UtcDateTime.ToString("O"), FetchedAt = at, IngestedAt = at,
                PrimaryUsedPercent = used, PrimaryWindowMinutes = 10080, PrimaryResetsAtUnix = reset.ToUnixTimeSeconds()
            }]);
            await Repository.InsertCodexRateLimitAccountLinksAsync([CodexRateLimitObservationExtractor.CreateAccountLink("observation", key, null, account,
                CodexRateLimitAccountEvidence.AppServerAccountHash, null, at, at)]);
            Host._snapshotRevisions.Advance(SnapshotSource.Codex);
        }

        /// <summary>A response of 16 tokens in a conversation of its own.</summary>
        public async Task UseAsync(string session)
        {
            var (id, file, n) = ("sample-" + session, Path.Combine(Sources.CodexSessionsRoot, session + ".jsonl"), ++_samples);
            var usage = new TokenUsage(16, 0, 0, 0, 0, 16);
            await Repository.CommitCollectorTokenBatchAsync([new TokenSample(id, "codex", session, Now.AddMinutes(-30).AddSeconds(n), usage, usage, false,
                    ProvenanceGrade.LocalExact) { LogicalEventKey = id, TokenOrdinal = n, SemanticFingerprint = id }],
                new(file, 100, 100, Now, null, Now), new("codex", file, 100, "batch-" + n, Now));
        }
    }

    public static async Task AccountsAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await using var world = await World.CreateAsync();
        world.SignIn("campus", "teacher", "claude_enterprise", 50, minutesAgo: 9);
        world.SignIn("home", "somebody", "claude_max", 25, minutesAgo: 9);
        world.Google("one", 10);
        world.Google("two", 20);
        world.Instances(("campus", "claudeAgent"), ("home", "claudeAgent"), ("one", "antigravity"), ("two", "antigravity"));
        await world.UseAsync("talk");
        await world.ReadLoginsAsync();
        await world.Host.StartAsync();
        // Whatever is read, Google comes last, and only when it may.
        var (gate, google) = (Task.CompletedTask, world.Host.OverviewGoogleQuota!);
        world.Host.OverviewGoogleQuota = async (at, days, token) =>
        {
            await Volatile.Read(ref gate).WaitAsync(token);
            return await google(at, days, token);
        };
        // Two answers within one minute would be one reading.
        await world.OpenAiAsync("aaaaaaaaaa", 40, secondsAgo: 150);
        var service = (OverviewSnapshotService)typeof(LocalDashboardHost)
            .GetField("_overviewSnapshots", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(world.Host)!;
        var local = new OverviewQuery("bootstrap", OverviewQuery.LocalZone());

        // Every account shows another percentage, so that tells whose numbers are there.
        static string Balances(OverviewPanel panel) => string.Join(" ", panel.Balances.Where(b => b.UsedPercent.HasValue)
            .Select(b => $"{b.Provider}:{b.UsedPercent}").Distinct());
        static string Lines(OverviewPanel panel) => string.Join(" ", panel.QuotaHistory.Where(line => line.Points.Any(p => p.UsedPercent.HasValue))
            .Select(line => $"{line.Provider}:{line.Points.Last(p => p.UsedPercent.HasValue).UsedPercent}").Distinct());
        static string Small(QuickLookSnapshot? look) => string.Join(" ", (look?.Rows ?? []).Where(row => row.RemainingPercent.HasValue)
            .Select(row => $"{row.Provider}:{100 - row.RemainingPercent}").Distinct());
        static decimal? Used(OverviewSnapshot shown) => shown.Data.Views.Openai.Usage.Single(p => p.Period == "all").Exact;

        async Task<OverviewSnapshot> UntilAsync(string what, Func<OverviewSnapshot, bool> done)
        {
            var began = Environment.TickCount64;
            while (true)
            {
                var shown = service.Get(local, viewer: false);
                if (done(shown)) return shown;
                Check(Environment.TickCount64 - began < 20_000, $"{what}: still {shown.RefreshState}, scope {shown.Fence.ScopeEpoch}, {Balances(shown.Data.Views.Overview)}, "
                    + $"lines {Lines(shown.Data.Views.Overview)}, {Used(shown)} used.");
                await Task.Delay(20, timeout.Token);
            }
        }
        Task<OverviewSnapshot> SettledAsync(string what, string balances) => UntilAsync(what, shown => shown is { RefreshPending: false, RefreshState: "ready" }
            && shown.Fence == world.Host._snapshotRevisions.Capture() && Balances(shown.Data.Views.Overview) == balances && Used(shown) == 16);

        async Task Change(string what, Func<Task> change, string left, string leftLines, string after)
        {
            var before = service.Get(local, viewer: false);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref gate, release.Task);
            await change();
            var shown = await UntilAsync(what + ", noticed", shown => shown.Fence.ScopeEpoch > before.Fence.ScopeEpoch);
            var (views, small) = (shown.Data.Views, Small(service.PeekQuickLook(local)));
            Check(shown is { RefreshPending: true, RefreshState: "refreshing" } && Used(shown) == 16 && shown.AsOf >= before.AsOf, $"{what}: {shown.RefreshState}, {Used(shown)} used.");
            Check(Balances(views.Overview) == left, $"{what}: {Balances(views.Overview)} are left instead of {left}.");
            Check(Lines(views.Overview) == leftLines, $"{what}: the lines {Lines(views.Overview)} are left instead of {leftLines}.");
            Check(small.Split(' ').Order().SequenceEqual(left.Split(' ').Order()), $"{what}: the small windows show {small} instead of {left}.");
            release.SetResult();
            var settled = await SettledAsync(what, after);
            Check(Small(service.PeekQuickLook(local)).Split(' ').Order().SequenceEqual(after.Split(' ').Order()), $"{what}: the small windows show {Small(service.PeekQuickLook(local))} in the end.");
        }

        await SettledAsync("at first", "openai:40 anthropic:50 anthropic:25 google:10 google:20");
        await Change("another teacher at the same place", () =>
        {
            world.SignIn("campus", "another teacher", "claude_enterprise", 51, minutesAgo: 5);
            return world.ReadLoginsAsync();
        }, left: "openai:40 anthropic:25 google:10 google:20", leftLines: "openai:40 anthropic:25 google:10 google:20",
            after: "openai:40 anthropic:51 anthropic:25 google:10 google:20");
        // The keys of both change with the place. Whose numbers they are does not. In the end only what was seen
        // at the new place counts as current.
        await Change("the same accounts at another place", () =>
        {
            world.Instances(("campus-b", "claudeAgent"), ("home-b", "claudeAgent"), ("one", "antigravity"), ("two", "antigravity"));
            world.SignIn("campus-b", "another teacher", "claude_enterprise", 51, minutesAgo: 4);
            world.SignIn("home-b", "somebody", "claude_max", 25, minutesAgo: 4);
            return world.ReadLoginsAsync();
        }, left: "openai:40 anthropic:51 anthropic:25 google:10 google:20", leftLines: "openai:40 anthropic:51 anthropic:25 google:10 google:20",
            after: "openai:40 anthropic:51 anthropic:25 google:10 google:20");
        await Change("a Google instance taken away", () =>
        {
            world.Instances(("campus-b", "claudeAgent"), ("home-b", "claudeAgent"), ("one", "antigravity"));
            return Task.CompletedTask;
        }, left: "openai:40 anthropic:51 anthropic:25 google:10", leftLines: "openai:40 anthropic:51 anthropic:25 google:10",
            after: "openai:40 anthropic:51 anthropic:25 google:10");
        // Who is signed in is looked at every few seconds. Nobody notices a change without having seen the first account.
        while (service.PeekWindowUpdate()?.Rows.Any(row => row.Provider == "openai" && row.RemainingPercent == 60) != true) await Task.Delay(20, timeout.Token);
        await Change("another OpenAI account", () => world.OpenAiAsync("bbbbbbbbbb", 41, secondsAgo: 30),
            left: "anthropic:51 anthropic:25 google:10", leftLines: "openai:40 anthropic:51 anthropic:25 google:10",
            after: "openai:41 anthropic:51 anthropic:25 google:10");
        Console.WriteLine("PASS the running service takes back the windows of the account that changed, and no others");
    }

    /// <summary>The figures as a page gets them: every pool keeps what was read last, and only a missing account takes it away.</summary>
    public static async Task FiguresAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await using var world = await World.CreateAsync();
        world.SignIn("campus", "teacher", "claude_enterprise", 50, minutesAgo: 9);
        world.SignIn("home", "somebody", "claude_max", 25, minutesAgo: 26 * 60);
        world.Google("one", 10);
        world.Google("two", 20, hoursAgo: 30);
        world.Instances(("campus", "claudeAgent"), ("home", "claudeAgent"), ("one", "antigravity"), ("two", "antigravity"));
        await world.UseAsync("talk");
        await world.ReadLoginsAsync();
        await world.Host.StartAsync();
        var (gate, google) = (Task.CompletedTask, world.Host.OverviewGoogleQuota!);
        Func<OverviewQuota, OverviewQuota> seen = quota => quota;
        world.Host.OverviewGoogleQuota = async (at, days, token) =>
        {
            await Volatile.Read(ref gate).WaitAsync(token);
            return Volatile.Read(ref seen)(await google(at, days, token));
        };
        await world.OpenAiAsync("aaaaaaaaaa", 40, secondsAgo: 150);
        using var client = new HttpClient { BaseAddress = new Uri(world.Host.BaseUri!, "api/v1/overview/") };
        client.DefaultRequestHeaders.Add("X-TokenScope-Token", world.Host.GetDashboardUri().Fragment["#token=".Length..]);
        client.DefaultRequestHeaders.Add("X-TokenScope-Quota", "1");

        async Task<(long Scope, bool Pending, string Shown)> PacketAsync()
        {
            using var packet = JsonDocument.Parse(await client.GetStringAsync("bootstrap?tz=UTC", timeout.Token));
            var root = packet.RootElement;
            return (root.GetProperty("scopeEpoch").GetInt64(), root.GetProperty("refreshPending").GetBoolean(), !root.TryGetProperty("quota", out var quota) ? ""
                : string.Join(" ", quota.EnumerateArray().Select(f => $"{f.GetProperty("id").GetString()}={f.GetProperty("left")}:{f.GetProperty("state").GetString()}")));
        }
        async Task ShowsAsync(string what, string expected)
        {
            var began = Environment.TickCount64;
            while (await PacketAsync() is var packet && (packet.Pending || packet.Shown != expected))
            {
                Check(Environment.TickCount64 - began < 12_000, $"{what}: the page gets\n  {packet.Shown}\ninstead of\n  {expected}");
                await Task.Delay(50, timeout.Token);
            }
        }
        // The account that has gone takes its figures along at once, before the new one has been read. Nobody else's change.
        async Task ChangeAsync(string what, Func<Task> change, string left, string after)
        {
            var (before, release) = (await PacketAsync(), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            Volatile.Write(ref gate, release.Task);
            await change();
            while (await PacketAsync() is var packet)
            {
                if (packet.Scope > before.Scope)
                {
                    // OpenAI's next reading may be there already: it does not wait for the overview.
                    Check(packet.Shown == left || packet.Shown == after, $"{what}: at first the page gets\n  {packet.Shown}\ninstead of\n  {left}");
                    break;
                }
                await Task.Delay(20, timeout.Token);
            }
            release.SetResult();
            await ShowsAsync(what, after);
        }

        const string openai = "openai.7d=60:current ", personal = "claude.personal.7d=75:last ", school = "claude.school.7d=50:current ",
            both = "google-2.gemini.7d=80:last google.gemini.7d=90:current";
        await ShowsAsync("a reading of yesterday", openai + personal + school + both);
        async Task<string> HistoryRefAsync(string route, bool optedIn)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, route);
            if (optedIn) request.Headers.Add("X-TokenScope-History-Refs", "1");
            using var response = await client.SendAsync(request, timeout.Token);
            response.EnsureSuccessStatusCode();
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
            var has = body.RootElement.TryGetProperty("historyMembers", out var members);
            Check(has == optedIn, "Only a history consumer requesting membership should receive it.");
            if (!optedIn) return "";
            var instances = members.GetProperty("google").EnumerateArray().ToArray();
            Check(instances.Length == 2 && instances.Select(i => i.GetProperty("historyRef").GetString()).Distinct().Count() == 2,
                "The two instances must be separately identifiable across a scope change.");
            var teacher = members.GetProperty("anthropic").EnumerateArray().Single(r => r.GetProperty("slot").GetString() == "school");
            return teacher.GetProperty("historyRef").GetString() ?? throw new InvalidOperationException("No school reference.");
        }
        await HistoryRefAsync("bootstrap?tz=UTC", false);
        var firstTeacher = await HistoryRefAsync("bootstrap?tz=UTC", true);
        Check(firstTeacher == await HistoryRefAsync("quota-history?days=7&tz=UTC&view=overview", true),
            "The same teacher has different history references for the day and the week.");
        async Task CheckAccountRunAsync(bool detailed, string expected)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "../quota/history?days=1");
            if (detailed) request.Headers.Add("X-TokenScope-Account-Runs", "1");
            using var response = await client.SendAsync(request, timeout.Token);
            response.EnsureSuccessStatusCode();
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
            var has = body.RootElement.TryGetProperty("accountRuns", out var runs);
            Check(has == detailed, "Codex ownership must be available only to the opted-in detail read.");
            if (!detailed) return;
            var last = runs.EnumerateArray().Last(r => r.GetProperty("windowName").GetString() == "primary");
            Check(last.GetProperty("accountKeySource").GetString() == "codex_account_id"
                && last.GetProperty("accountKey").GetString() == expected, "The detail read lost the native account.");
        }
        await CheckAccountRunAsync(false, "");
        await CheckAccountRunAsync(true, "aaaaaaaaaa");
        Volatile.Write(ref seen, _ => throw new FileNotFoundException("fixture"));
        world.Host._snapshotRevisions.Advance(SnapshotSource.Ag);
        await ShowsAsync("Google cannot be read", openai + personal + school + "google-2.gemini.7d=80:last google.gemini.7d=90:last");
        // What the reader says when two readings of the same moment differ.
        Volatile.Write(ref seen, quota => quota with
        {
            Balances = [.. quota.Balances.Select(b => b.UsedPercent == 10 ? b with { ObservedAt = null, ResetAt = null, UsedPercent = null, RemainingPercent = null,
                State = "unavailable", Basis = "gap", ValidUntil = null, Reasons = ["conflict"] } : b)]
        });
        world.Host._snapshotRevisions.Advance(SnapshotSource.Ag);
        await ShowsAsync("two readings of Google differ", openai + personal + school + "google-2.gemini.7d=80:last google.gemini.7d=90:conflict");
        Volatile.Write(ref seen, quota => quota);
        world.Host._snapshotRevisions.Advance(SnapshotSource.Ag);
        await ShowsAsync("Google is back", openai + personal + school + both);

        Task Teacher(string who, double used, int minutesAgo)
        {
            world.SignIn("campus", who, "claude_enterprise", used, minutesAgo);
            return world.ReadLoginsAsync();
        }
        await ChangeAsync("another teacher", () => Teacher("another teacher", 51, 5), openai + personal + both, openai + personal + "claude.school.7d=49:current " + both);
        Check(firstTeacher != await HistoryRefAsync("bootstrap?tz=UTC", true), "A replacement teacher inherited the old history reference.");
        await ChangeAsync("the first teacher again", () => Teacher("teacher", 50, 3), openai + personal + both, openai + personal + school + both);
        await ChangeAsync("another OpenAI account", () => world.OpenAiAsync("bbbbbbbbbb", 41, secondsAgo: 88), personal + school + both,
            "openai.7d=59:current " + personal + school + both);
        await CheckAccountRunAsync(true, "bbbbbbbbbb");

        // Between two packets the stream brings what OpenAI says next, with the whole list around it.
        using var stream = await client.GetAsync(new Uri(world.Host.BaseUri!, "api/v1/events"), HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        using var lines = new StreamReader(await stream.Content.ReadAsStreamAsync(timeout.Token));
        await lines.ReadLineAsync(timeout.Token);
        await world.OpenAiAsync("bbbbbbbbbb", 43, secondsAgo: 20);
        var line = "";
        while (line is not null && !(line.StartsWith("data: ", StringComparison.Ordinal) && line.Contains("\"left\":57", StringComparison.Ordinal)))
            line = await lines.ReadLineAsync(timeout.Token);
        Check(line?.Contains("claude.school.7d", StringComparison.Ordinal) == true, "The stream leaves out what has not changed: " + line);
        Console.WriteLine("PASS every pool keeps what was read last until its account has gone");
    }

    private static HttpClient HistoryClient(World world)
    {
        var client = new HttpClient { BaseAddress = new Uri(world.Host.BaseUri!, "api/v1/") };
        client.DefaultRequestHeaders.Add("X-TokenScope-Token", world.Host.GetDashboardUri().Fragment["#token=".Length..]);
        return client;
    }

    private static async Task<JsonElement> HistoryPacketAsync(HttpClient client, CancellationToken token,
        string route = "claude/scheme-b", string? refs = "1")
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, route);
        if (refs is not null) request.Headers.Add("X-TokenScope-History-Refs", refs);
        using var response = await client.SendAsync(request, token);
        response.EnsureSuccessStatusCode();
        return JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync(token));
    }

    private static JsonElement Slot(JsonElement rows, string slot) =>
        rows.EnumerateArray().Single(row => row.GetProperty("slot").GetString() == slot);

    private static JsonElement Profile(World world, string folder) => JsonSerializer.Deserialize<JsonElement>(
        File.ReadAllText(Path.Combine(world.Sources.Root, "claude-" + folder, ".claude.json"))).GetProperty("oauthAccount");

    public static async Task ClaudeSchemeHistoryRefsAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var world = await World.CreateAsync();
        world.SignIn("campus", "teacher", "claude_enterprise", 5, minutesAgo: 10);
        world.Instances(("campus", "claudeAgent"));
        await world.ReadLoginsAsync();
        await world.Host.StartAsync();
        using var client = HistoryClient(world);

        // The native answer must identify the login even before the overview reads it.
        var (gate, read) = (Task.CompletedTask, world.Host.OverviewClaudeQuota!);
        world.Host.OverviewClaudeQuota = async (at, days, token) =>
        {
            await Volatile.Read(ref gate).WaitAsync(token);
            return await read(at, days, token);
        };
        var mismatches = new List<string>();
        async Task<(string Organization, string Personal, string Scope)> ReadAsync(string instance, string who, int used, int minutesAgo)
        {
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref gate, release.Task);
            JsonElement native;
            try
            {
                world.SignIn(instance, who, "claude_max", used, minutesAgo);
                world.Instances(("campus", "claudeAgent"), (instance, "claudeAgent"));
                await world.ReadLoginsAsync();
                native = await HistoryPacketAsync(client, timeout.Token);
            }
            finally { release.SetResult(); }

            var accounts = native.GetProperty("accounts");
            var personal = Slot(accounts, "personal");
            Check(personal.GetProperty("history").EnumerateArray().Last().GetProperty("usedPercent").GetDouble() == used,
                "The native answer did not show the new personal reading.");
            var wire = native.GetRawText();
            foreach (var login in new[] { Profile(world, "campus"), Profile(world, "home") })
                foreach (var field in new[] { "accountUuid", "organizationUuid" })
                {
                    var id = login.GetProperty(field).GetString()!;
                    Check(!wire.Contains(id, StringComparison.OrdinalIgnoreCase) && !wire.Contains(id.Replace("-", ""), StringComparison.OrdinalIgnoreCase)
                        && !wire.Contains(ClaudeQuotaSignalKeys.Digest(id)), "Scheme B exposed a private login identifier.");
                }

            async Task<JsonElement> MembersAsync(string route)
            {
                var packet = await HistoryPacketAsync(client, timeout.Token, route);
                while (packet.GetProperty("refreshPending").GetBoolean())
                {
                    await Task.Delay(25, timeout.Token);
                    packet = await HistoryPacketAsync(client, timeout.Token, route);
                }
                Check(packet.GetProperty("bootId").GetString() == native.GetProperty("bootId").GetString(), "Different host runs.");
                return packet.GetProperty("historyMembers").GetProperty("anthropic");
            }
            var day = await MembersAsync("overview/bootstrap?tz=UTC");
            var week = await MembersAsync("overview/quota-history?days=7&tz=UTC&view=overview");
            string Compare(string slot)
            {
                var account = Slot(accounts, slot);
                var daily = Slot(day, slot);
                var weekly = Slot(week, slot);
                var scope = account.GetProperty("scopeKey").GetString();
                var expected = daily.GetProperty("historyRef").GetString();
                Check(scope is not null && daily.GetProperty("scopeKey").GetString() == scope && weekly.GetProperty("scopeKey").GetString() == scope
                    && expected is { Length: 32 } && expected.All(char.IsAsciiHexDigitLower) && weekly.GetProperty("historyRef").GetString() == expected,
                    $"The day and week did not identify the same verified {slot} login as Scheme B.");
                if (!account.TryGetProperty("historyRef", out var actual))
                    mismatches.Add($"{slot} missing at -{minutesAgo}m");
                else if (actual.GetString() != expected)
                    mismatches.Add($"{slot} differs at -{minutesAgo}m");
                return expected!;
            }
            return (Compare("school"), Compare("personal"), personal.GetProperty("scopeKey").GetString()!);
        }

        var first = await ReadAsync("home", "first", 80, 9);
        var moved = await ReadAsync("home-b", "first", 81, 6);
        var changed = await ReadAsync("home-b", "second", 55, 3);
        Check(first.Organization != first.Personal && first.Organization == moved.Organization && first.Organization == changed.Organization
            && first.Scope != moved.Scope && first.Personal == moved.Personal && changed.Personal != moved.Personal
            && changed.Personal != changed.Organization, "History references confused a move with a change of login.");
        Check(mismatches.Count == 0, "Opted-in Scheme B historyRef: " + string.Join(", ", mismatches));
    }

    public static async Task ClaudeSchemeHistoryOmissionsAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var world = await World.CreateAsync();
        world.SignIn("home", "first", "claude_max", 80, minutesAgo: 9);
        world.Instances(("home", "claudeAgent"));
        await world.ReadLoginsAsync();
        await world.Host.StartAsync();
        using var client = HistoryClient(world);
        async Task OrdinaryAsync(string? header)
        {
            var packet = await HistoryPacketAsync(client, timeout.Token, refs: header);
            Check(Slot(packet.GetProperty("accounts"), "personal").GetProperty("accountKey").ValueKind == JsonValueKind.String
                && !packet.GetRawText().Contains("\"historyRef\""), "The ordinary Scheme B response lost the login or leaked a historyRef.");
        }
        await OrdinaryAsync(null);
        var optedIn = await HistoryPacketAsync(client, timeout.Token);
        var school = Slot(optedIn.GetProperty("accounts"), "school");
        Check(school.GetProperty("state").GetString() == "missing" && !school.TryGetProperty("historyRef", out _),
            "An empty slot got a historyRef.");
        await OrdinaryAsync(null);
        await OrdinaryAsync("0");

        // A label still selects this account's real history after sign-out, but cannot verify a login.
        var key = ClaudeQuotaSignalKeys.Digest(Profile(world, "home").GetProperty("accountUuid").GetString()!);
        var store = new ClaudeQuotaSignalStore(Path.Combine(world.Sources.Root, "claude.db"), world.Host._snapshotRevisions);
        await store.SetMetaAsync("setting." + ClaudeCodeAnalyticsService.DesktopAccountLabelsKey,
            JsonSerializer.Serialize(new Dictionary<string, string> { [key] = "personal" }), timeout.Token);
        world.Instances();
        await world.ReadLoginsAsync();
        var offline = await HistoryPacketAsync(client, timeout.Token);
        var personal = Slot(offline.GetProperty("accounts"), "personal");
        Check(personal.GetProperty("accountKey").GetString() == key[..16] && personal.GetProperty("scopeKey").ValueKind == JsonValueKind.String
            && personal.GetProperty("history").GetArrayLength() > 0 && !personal.TryGetProperty("historyRef", out _),
            "An offline label must keep the history without claiming a verified login.");
        Check(Slot(optedIn.GetProperty("accounts"), "personal").TryGetProperty("historyRef", out var active)
            && active.GetString() is { Length: 32 } id && id.All(char.IsAsciiHexDigitLower),
            "The opted-in read after an ordinary read lacked a valid historyRef for the one signed-in account.");
    }
}
