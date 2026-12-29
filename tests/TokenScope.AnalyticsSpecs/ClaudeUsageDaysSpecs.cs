using System.Text.Json;
using TokenScope.Core.ClaudeCode;

/// <summary>
/// The usage of the last day as <see cref="ClaudeRecordedUsageSpecs"/> checks it, through histories made up in another
/// way: days on end as a machine lives them. A plan is told once a day, a directory turns up later than it was first
/// used, a login is known by the last moment that agreed with it, and the list of logins is behind what is stored.
/// </summary>
internal static class ClaudeUsageDaysSpecs
{
    // After the newest price these days use: before it nothing is answered from memory.
    private static readonly DateTimeOffset Start = ClaudeModelPricing.ReferenceFor("claude-sonnet-5-6").RecordedAt.AddDays(1).AddMilliseconds(125);

    /// <summary>The first login of a directory can be older than what is kept. The plans since then are still needed.</summary>
    public static async Task DirectoryThatTurnsUpLaterAsync()
    {
        foreach (var last in new[] { 2, 26 })
        {
            await using var days = await Days.CreateAsync(1, most: 5_000);
            var (one, two) = (days.Places[0], days.Places[1]);
            await days.RootAsync(one);
            await days.RootAsync(two);
            await days.LinkAsync(one, 0, "open", days.Now.AddDays(-10));
            for (var hours = last + 96; hours >= last; hours -= 24) await days.PlanAsync(one, days.Now.AddHours(-hours));
            foreach (var (hours, percent) in new[] { (20, 10), (12, 25), (1, 45) }) await days.DecideAsync(await days.ReadingAsync(one, days.Now.AddHours(-hours), percent, decided: false), 0);
            days.Bind();
            await days.CompareAsync("before");
            Expect(days.Kept == 1, "The usage is not kept.");

            // It has been there for six days. Nobody is signed in to it now, so the list of logins stays as it is.
            await days.LinkAsync(two, 1, "open", days.Now.AddDays(-6));
            days.Now += TimeSpan.FromSeconds(5);
            await days.CompareAsync($"a directory first used six days ago, with the last plan {last} hours ago");
            Expect(days.Kept == 2, "The usage is not kept any more.");
        }
        Console.WriteLine("PASS a directory that turns up later leaves the plans of the others alone");
    }

    /// <summary>Three things that cannot be followed. Each costs a read of the whole day, or leaves the answer to the original.</summary>
    public static async Task UncertainIsReadInFullAsync()
    {
        await using var days = await Days.CreateAsync(4, most: 5_000);
        var one = days.Places[0];
        await days.RootAsync(one);
        await days.LinkAsync(one, 0, "open", days.Now.AddDays(-3));
        await days.PlanAsync(one, days.Now.AddDays(-2));
        await days.ReadingAsync(one, days.Now.AddHours(-20), 10);
        await days.ReadingAsync(one, days.Now.AddHours(-1), 45);
        days.Bind();
        await days.CompareAsync("at first");
        async Task CostsAsync(string what, int reads, int kept)
        {
            days.Now += TimeSpan.FromSeconds(5);
            var (before, answers) = (days.Book.Counts, days.Kept);
            await days.CompareAsync(what);
            var after = days.Book.Counts;
            Expect((after.Usage - before.Usage, days.Kept - answers, after.Built) == (reads, kept, before.Built),
                $"{what}: {after.Usage - before.Usage} reads of the whole day and {days.Kept - answers} answers from memory, {before}, then {after}.");
        }
        await days.ReadingAsync(one, days.Now.AddMilliseconds(-1), 46);
        await CostsAsync("a reading, which can be followed", reads: 0, kept: 1);
        await days.LinkAsync(one, 0, "open", days.Now.AddDays(-9), "session_owner");
        await CostsAsync("a login before all the others of its directory", reads: 1, kept: 1);
        await days.PlanAsync(one, days.Now.AddHours(-40));
        await CostsAsync("a plan from before the period", reads: 1, kept: 1);
        await days.RunAsync("UPDATE cc_instance_roots SET instance_ids='one,other';");
        await CostsAsync("another name for a directory", reads: 1, kept: 1);
        // Recorded by a clock that was an hour ahead: at this moment nobody can know of it yet.
        days.Now += TimeSpan.FromHours(1);
        await days.ReadingAsync(one, days.Now.AddMilliseconds(-1), 47);
        days.Now -= TimeSpan.FromHours(1);
        await CostsAsync("something recorded in an hour", reads: 0, kept: 0);
        Console.WriteLine("PASS what cannot be followed is read in full, or left to the original");
    }

    /// <summary>
    /// The same from files, by the application itself: a directory of long ago that nobody is signed in to is added to T3.
    /// What the page says about the account that is signed in must stay what reading everything says.
    /// </summary>
    public static async Task OldDirectoryIsAddedToT3Async()
    {
        var files = await ClaudeForecastNativeSpecs.Source.CreateAsync();
        var book = new ClaudePageBook(files.Store.DatabasePath, logins: () => files.Signals.Store.ForecastBindings);
        try
        {
            // The plan was told 27 hours ago, as it is once a day, to a login that is known since 30 hours. Two readings of the week came after it.
            var told = files.At.AddHours(-27);
            WriteConfig(files, files.Folder, "backups/.claude.json.backup.0", files.At.AddHours(-30), 4, files.At.AddHours(-51));
            WriteConfig(files, files.Folder, "backups/.claude.json.backup.1", files.At.AddHours(-20), 10, told);
            WriteConfig(files, files.Folder, ".claude.json", files.At, 45, told);
            await files.ApplyAsync(17);
            await files.Signals.RunOnceAsync();
            var page = new ClaudeCodeAnalyticsService(files.Store, () => new ClaudeCodeCollectorStatus("ready", [], 0, files.At, files.At, 0, null), files.Desktop)
                { QuotaSource = () => files.Signals, Book = book };
            async Task SameAsync(string when)
            {
                await Task.Delay(5);
                var now = DateTimeOffset.UtcNow;
                async Task<string> Says(ClaudeCodeAnalyticsService service) => JsonSerializer.Serialize((await service.GetOverviewAsync(now, default, files.Account, "UTC", "24h"))
                    .AccountModels.Single(row => row.AccountKey == files.Account).Recorded24h);
                var (kept, whole) = (await Says(page), await Says(files.Analytics));
                Expect(whole.Contains("\"Points\":35", StringComparison.Ordinal), $"{when}: reading everything does not find the change of 35 points: {whole}");
                ClaudePageBookSpecs.ExpectSame(when, kept, whole);
                using var lease = await book.OpenAsync(now, null, default);
                Expect(lease?.Usage?.At(now) is not null, when + ": the usage is not kept.");
            }
            await SameAsync("before");

            var old = Path.Combine(files.Root, "old");
            Directory.CreateDirectory(Path.Combine(old, "backups"));
            await File.WriteAllTextAsync(Path.Combine(old, ".claude.json"), "{}");
            WriteConfig(files, old, "backups/.claude.json.backup.1", files.At.AddDays(-5), 3, null);
            await File.WriteAllTextAsync(Path.Combine(files.Home, "userdata", "settings.json"), JsonSerializer.Serialize(new { providerInstances = new
            {
                fixture = new { driver = "claudeAgent", config = new { homePath = files.Folder } },
                later = new { driver = "claudeAgent", config = new { homePath = old } }
            } }));
            await files.Signals.RunOnceAsync();
            Expect(await files.CountAsync("SELECT COUNT(*) FROM claude_instance_account_links WHERE instance='later';") == 1, "The old directory has no login.");
            await SameAsync("with an old directory");
        }
        finally
        {
            await book.CloseAsync();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(files.Root, recursive: true);
        }
        Console.WriteLine("PASS an old directory that is added to T3 leaves what the page says about the other account alone");
    }

    private static void WriteConfig(ClaudeForecastNativeSpecs.Source files, string folder, string name, DateTimeOffset at, double percent, DateTimeOffset? told)
    {
        var account = new Dictionary<string, object>
        {
            ["accountUuid"] = files.Actor, ["organizationUuid"] = files.Organization, ["organizationType"] = "claude_enterprise", ["organizationRateLimitTier"] = "fixture_tier"
        };
        if (told is { } time) account["profileFetchedAt"] = time.ToUnixTimeMilliseconds();
        File.WriteAllText(Path.Combine(folder, name), JsonSerializer.Serialize(new
        {
            oauthAccount = account,
            cachedUsageUtilization = new { accountUuid = files.Actor, fetchedAtMs = at.ToUnixTimeMilliseconds(), utilization = new { limits = new object[]
                { new { kind = "weekly_all", is_active = true, percent_precise = percent, resets_at = files.At.AddDays(4).ToString("O") } } } }
        }));
    }

    public static async Task RandomDaysAsync()
    {
        var (steps, kept, read) = (0, 0, 0);
        await RandomSeeds.RunAsync("Claude usage through days", 8, async seed =>
        {
            await using var days = await Days.CreateAsync(seed);
            await days.FillAsync();
            await days.CompareAsync($"seed {seed}, first read");
            var since = new List<string>();
            for (var step = 1; step <= 260; step++)
            {
                since.Add(await days.LiveAsync());
                Interlocked.Increment(ref steps);
                if (days.Random.Next(3) == 0) continue;
                await days.CompareAsync($"seed {seed}, step {step}, after {string.Join(", ", since)}");
                since.Clear();
            }
            Interlocked.Add(ref kept, days.Kept);
            Interlocked.Add(ref read, days.Book.Counts.Usage);
        });
        Expect(kept > steps * 0.4 && read < kept * 0.4, $"Of {steps} steps {kept} were answered from memory, after {read} reads of everything.");
        Console.WriteLine($"PASS the last day's usage through days equals one from all evidence ({steps} steps, {kept} answers from memory, {read} reads of everything)");
    }

    private static void Expect(bool condition, string message) => ClaudePageBookSpecs.Expect(condition, message);

    private sealed class Place(string name, string session)
    {
        public string Name => name;
        public string Root => $@"C:\roots\{name}";
        public string Session => session;
        public string Parent => $@"{Root}\{session}.jsonl";
        public string Child(int n) => $@"{Root}\{session}\agent-{n}.jsonl";
        public string Copy => $@"{Root}\resumed.jsonl";
        /// <summary>Who is signed in, or -1.</summary>
        public int Person { get; set; } = -1;
        /// <summary>Whether the config of today says so as well. Otherwise nobody is on the list of logins.</summary>
        public bool SignedIn { get; set; } = true;
        public bool Known { get; set; }
        public DateTimeOffset Agreed { get; set; }
        public DateTimeOffset NextPlan { get; set; }
        public string Plan { get; set; } = "team";
        public int Segments { get; set; }
        public int Owner { get; set; } = -1;
    }

    private sealed class Days : ClaudeLedgerWorld
    {
        private static readonly string[] Models = ["claude-opus-5-6", "claude-opus-5-6", "claude-sonnet-5-6", "claude-haiku-5-5", "claude-fable-5-2", "deepseek-v4.1-flash"];
        // Complete keys. The last one is nobody this machine knows.
        private readonly (string Account, string Org)[] _people;
        private ClaudeQuotaSignalStore.NativeBindings? _bindings;
        private TimeSpan _back;
        private int _number;
        private double _percent;

        public Place[] Places { get; }
        public ClaudeQuotaSignalStore Quota { get; }
        public ClaudePageBook Book { get; }
        public int Kept { get; private set; }

        private Days(int seed, int? most) : base(seed, Start.AddMinutes(seed % 1_440))
        {
            Quota = new(Store.DatabasePath);
            Book = new(Store.DatabasePath, null, () => _bindings, most ?? (Random.Next(3) == 0 ? Random.Next(10, 60) : 5_000));
            string Key() => Convert.ToHexString([.. NextGuid().ToByteArray(), .. NextGuid().ToByteArray()]).ToLowerInvariant();
            _people = [.. Enumerable.Range(0, 4).Select(_ => (Key(), Key()))];
            // One account can be in two organizations.
            if (Random.Next(3) == 0) _people[1].Account = _people[0].Account;
            Places = [.. new[] { "one", "two", "three", "four", "five" }.Select(name => new Place(name, NextGuid().ToString("D")))];
        }

        public static async Task<Days> CreateAsync(int seed, int? most = null)
        {
            var days = new Days(seed, most);
            await days.Store.InitializeAsync();
            await days.Quota.InitializeAsync();
            await days.OpenAsync();
            return days;
        }

        public override async ValueTask DisposeAsync()
        {
            await Book.CloseAsync();
            await base.DisposeAsync();
        }

        public async Task CompareAsync(string when)
        {
            using var lease = await Book.OpenAsync(Now, null, default);
            Expect(lease is not null, when + ": the ledger is not kept.");
            if (lease!.Usage?.At(Now) is not { } kept) return;
            Kept++;
            ClaudePageBookSpecs.ExpectSame(when, Text(kept), Text(await Quota.ReadUsageAsync(_bindings!, Now, default)));
        }

        private string Text(ClaudeQuotaSignalStore.UsageEvidence evidence)
        {
            bool IsToday(DateTimeOffset at) => at >= Now.AddHours(-24) && at < Now;
            return JsonSerializer.Serialize(new
            {
                evidence.People, Side = evidence.Side.Where(call => IsToday(call.At)), Calls = evidence.Calls.Where(call => IsToday(call.At)),
                Observations = evidence.Observations.Where(reading => IsToday(reading.Fact.At))
            });
        }

        private string Stamp => Time(Now.AddMilliseconds(-Random.Next(1, 900)));
        private static string Short(string key) => key[..10];
        private Place Somewhere() => Any([.. Places.Where(place => place.Known)]);
        // Mostly just now, at times the very same moment as something else.
        private DateTimeOffset Lately() => Random.Next(4) switch { 0 => new(Now.UtcTicks - Now.UtcTicks % TimeSpan.TicksPerMinute, TimeSpan.Zero), _ => Now.AddMilliseconds(-Random.Next(1, 40_000)) };

        /// <summary>The list of logins as the last pass of the collector leaves it.</summary>
        public void Bind()
        {
            var identities = new ClaudeQuotaIdentities();
            foreach (var (account, org) in _people[..3])
            {
                identities.Register(ClaudeIdentityKind.Account, account);
                identities.Register(ClaudeIdentityKind.Organization, org);
            }
            _bindings = new(identities.Freeze(), [.. Places.Where(place => place.Person >= 0 && place.SignedIn)
                .Select(place => new ClaudeQuotaSignalStore.NativeLogin(place.Name, Short(_people[place.Person].Account), Short(_people[place.Person].Org)))
                .OrderBy(login => login.Instance, StringComparer.Ordinal)], null);
        }

        public async Task RootAsync(Place place)
        {
            place.Known = true;
            await RunAsync("INSERT OR IGNORE INTO cc_instance_roots(root_path,instance_ids,first_seen_at,last_seen_at) VALUES($root,$name,$stamp,$stamp);",
                ("$root", place.Root), ("$name", place.Name), ("$stamp", Stamp));
        }

        public async Task LinkAsync(Place place, int person, string action, DateTimeOffset at, string evidence = "claude_json_snapshot")
        {
            await RunAsync("""
                INSERT OR IGNORE INTO claude_instance_account_links(instance,account_key,org_key,action,at,evidence,rule_version,recorded_at)
                VALUES($instance,$account,$org,$action,$at,$evidence,'quota-signal-association-v2',$stamp);
                """, ("$instance", place.Name), ("$account", Short(_people[person].Account)), ("$org", Short(_people[person].Org)), ("$action", action),
                ("$at", Time(at)), ("$evidence", evidence), ("$stamp", Stamp));
            if (action != "open") return;
            place.Person = person;
            if (at > place.Agreed) place.Agreed = at;
        }

        public Task DecideAsync(string key, int person, string? reason = null) => RunAsync("""
            INSERT INTO claude_signal_decisions(event_key,account_key,org_key,basis,reason,series_check,rule_version,recorded_at)
            VALUES($key,$account,$org,'spec',$reason,'spec','quota-signal-association-v2',$stamp);
            """, ("$key", key), ("$account", reason is null ? Short(_people[person].Account) : null), ("$org", reason is null ? Short(_people[person].Org) : null),
            ("$reason", reason), ("$stamp", Stamp));

        private async Task<string> ObserveAsync(string source, string? channel, DateTimeOffset at, string? plan, string? tier, string? details = null)
        {
            var key = $"signal-{++_number}";
            await RunAsync("""
                INSERT INTO cc_quota_observations(observation_key,source,source_record_id,observed_at,observed_at_raw,ingested_at,instance,account_basis,plan_type,
                    rate_limit_tier,event_status,event_limit_type,extra_json,content_hash)
                VALUES($key,$source,'0123456789',$at,'',$stamp,$channel,'spec',$plan,$tier,'allowed','five_hour',$details,'');
                """, ("$key", key), ("$source", source), ("$at", Time(at)), ("$stamp", Stamp), ("$channel", channel), ("$plan", plan), ("$tier", tier), ("$details", details));
            return key;
        }

        public async Task PlanAsync(Place place, DateTimeOffset at)
        {
            var key = await ObserveAsync(ClaudeQuotaSources.ClaudeConfigProfile, "t3:" + place.Name, at, place.Plan, "tier");
            await DecideAsync(key, place.Person);
        }

        public async Task<string> ReadingAsync(Place place, DateTimeOffset at, double percent, string? source = null, bool decided = true)
        {
            source ??= ClaudeQuotaSources.ClaudeConfigCache;
            var channel = source == ClaudeQuotaSources.ClaudeConfigCache ? "t3:" + place.Name : source == ClaudeQuotaSources.T3ProviderLog ? place.Name : null;
            var key = await ObserveAsync(source, channel, at, source == ClaudeQuotaSources.ClaudeConfigCache ? place.Plan : null, "tier",
                """{"weekly_scoped_shares":[{"limit_index":2,"allowance_percent_of_weekly":50,"used_percent_of_weekly":7}]}""");
            var reset = Time(new DateTimeOffset(at.Date, TimeSpan.Zero).AddDays(4));
            foreach (var scope in new[] { ClaudeQuotaScopes.WeeklyAll, ClaudeQuotaScopes.WeeklyScoped })
                await RunAsync("""
                    INSERT INTO cc_quota_readings(reading_key,observation_key,source,observed_at,window_key,limit_scope,scope_model,used_percent,value_scale,rounding,
                        resolution_points,resets_at,is_active,extra_json) VALUES($reading,$key,$source,$at,'spec',$scope,$model,$percent,'percent','floor',1,$reset,1,'{"limit_index":2}');
                    """, ("$reading", $"{key}-{scope}"), ("$key", key), ("$source", source), ("$at", Time(at)), ("$scope", scope),
                    ("$model", scope == ClaudeQuotaScopes.WeeklyScoped ? "Fable" : null), ("$percent", percent), ("$reset", reset));
            if (decided) await DecideAsync(key, Math.Max(place.Person, 0), Random.Next(12) == 0 ? "phase_conflict" : null);
            return key;
        }

        // The owner record at the top of a run. It begins with the first response after it.
        private async Task RunBeginsAsync(Place place, DateTimeOffset? at)
        {
            place.Owner = place.Person;
            await RunAsync("""
                INSERT INTO cc_owner_segments(path,seq,root_path,session_id,owner_account,owner_organization,starts_at,recorded_at)
                VALUES($path,$seq,$root,$session,$account,$org,$at,$stamp);
                """, ("$path", place.Parent), ("$seq", ++place.Segments), ("$root", place.Root), ("$session", place.Session), ("$account", _people[place.Owner].Account[..16]),
                ("$org", _people[place.Owner].Org[..16]), ("$at", at is { } time ? Time(time) : null), ("$stamp", Stamp));
        }

        /// <summary>A response in the file of a run, or in that of a child, which only knows its parent.</summary>
        public async Task RespondAsync(Place place, DateTimeOffset at, bool settled = true)
        {
            var child = Random.Next(3) == 0;
            var (key, path) = ($"msg_{++_number}", child ? place.Child(Random.Next(2)) : place.Parent);
            if (!child) await RunAsync("UPDATE cc_owner_segments SET starts_at=$at WHERE path=$path AND starts_at IS NULL;", ("$at", Time(at)), ("$path", place.Parent));
            await RunAsync("""
                INSERT INTO cc_messages(message_key,session_id,observed_at,model,input_tokens,output_tokens,cache_write_5m_tokens,cache_write_1h_tokens,
                    cache_read_tokens,is_sidechain,speed,source_path) VALUES($key,$session,$at,$model,$input,$output,0,$hour,$read,$side,'standard',$path);
                INSERT INTO cc_message_sources(message_key,source_path,root_path,session_id,is_subagent,parent_path,observed_at,owner_account,owner_organization,owner_seq,origin,first_seen_at)
                VALUES($key,$path,$root,$session,$side,$parent,$at,$account,$org,$seq,'scan',$stamp);
                """, ("$key", key), ("$session", place.Session), ("$at", Time(at)), ("$model", Any(Models)), ("$input", Random.Next(40)), ("$output", Random.Next(1, 900)),
                ("$hour", Random.Next(300)), ("$read", Random.Next(20_000)), ("$side", child ? 1 : 0), ("$path", path), ("$root", place.Root), ("$parent", child ? place.Parent : null),
                ("$account", child || place.Owner < 0 ? null : _people[place.Owner].Account[..16]), ("$org", child || place.Owner < 0 ? null : _people[place.Owner].Org[..16]),
                ("$seq", child ? 0 : place.Segments), ("$stamp", Stamp));
            await LineAsync(key, path);
            if (settled) await SettleAsync(key, child, child ? null : place.Owner);
        }

        private Task LineAsync(string key, string path) => RunAsync("""
            INSERT OR IGNORE INTO cc_message_observations(message_key,source_path,input_tokens,output_tokens,cache_write_5m_tokens,cache_write_1h_tokens,
                cache_read_tokens,web_search_requests,model,origin,first_seen_at,accepted)
            SELECT message_key,$path,input_tokens,output_tokens,cache_write_5m_tokens,cache_write_1h_tokens,cache_read_tokens,web_search_requests,model,'scan',$stamp,1
            FROM cc_messages WHERE message_key=$key;
            """, ("$key", key), ("$path", path), ("$stamp", Stamp));

        private async Task SettleAsync(string key, bool child, int? owner)
        {
            var account = child ? await ScalarAsync($"""
                SELECT a.owner_account FROM cc_message_sources s JOIN cc_messages m USING(message_key) JOIN cc_owner_segments a ON a.path=s.parent_path AND a.starts_at<=m.observed_at
                WHERE s.message_key='{key}' ORDER BY a.starts_at DESC, a.seq DESC LIMIT 1;
                """) as string : owner is >= 0 ? _people[owner.Value].Account[..16] : null;
            await RunAsync("""
                BEGIN;
                INSERT INTO cc_attribution_decisions(message_key,account,evidence,rules,decided_at) VALUES($key,$account,$evidence,'3',$stamp);
                INSERT INTO cc_message_attribution(message_key,account,evidence,decision_id,rules,updated_at) VALUES($key,$account,$evidence,last_insert_rowid(),'3',$stamp)
                ON CONFLICT(message_key) DO UPDATE SET account=excluded.account, evidence=excluded.evidence, decision_id=excluded.decision_id, updated_at=excluded.updated_at;
                COMMIT;
                """, ("$key", key), ("$account", account), ("$evidence", account is null ? "none" : child ? "session-owner-parent" : "session-owner"), ("$stamp", Stamp));
        }

        public async Task FillAsync()
        {
            for (var n = 0; n < Random.Next(1, 3); n++)
            {
                var place = Places[n];
                await RootAsync(place);
                await LinkAsync(place, n, "open", Now.AddDays(-Random.Next(2, 9)), "session_owner");
                for (var hours = 24 * Random.Next(1, 7) + Random.Next(27); hours > 0; hours -= 24 + Random.Next(4)) await PlanAsync(place, Now.AddHours(-hours).AddMinutes(-Random.Next(50)));
                place.NextPlan = Now.AddHours(Random.Next(24));
                await RunBeginsAsync(place, Now.AddDays(-2));
                for (var responses = 25; responses > 0; responses--) await RespondAsync(place, Now.AddMinutes(-Random.Next(1, 30 * 60)));
                for (var hours = 29; hours > 0; hours -= Random.Next(1, 6)) await ReadingAsync(place, Now.AddHours(-hours), _percent += Random.NextDouble() * 3);
                place.Agreed = Now.AddMinutes(-31);
                await LinkAsync(place, n, "open", place.Agreed);
            }
            Bind();
        }

        /// <summary>Some time goes by, and something happens.</summary>
        public async Task<string> LiveAsync()
        {
            Now += Random.Next(40) switch
            {
                < 8 => TimeSpan.Zero, < 18 => TimeSpan.FromMilliseconds(Random.Next(1, 900)), < 28 => TimeSpan.FromSeconds(Random.Next(1, 90)),
                < 36 => TimeSpan.FromMinutes(Random.Next(1, 60)), < 39 => TimeSpan.FromHours(Random.Next(1, 9)), _ => TimeSpan.FromHours(Random.Next(20, 60))
            };
            if (_back > TimeSpan.Zero && Random.Next(4) == 0) (Now, _back) = (Now + _back, TimeSpan.Zero);
            // A pass of the collector ends with the list of logins. One that is going on has stored more than it has said.
            if (Random.Next(3) == 0) Bind();
            foreach (var due in Places)
                if (due.Person >= 0 && due.SignedIn && due.NextPlan <= Now)
                {
                    due.NextPlan = Now.AddHours(24 + Random.Next(4));
                    await PlanAsync(due, Lately());
                    return $"the plan of {due.Name}";
                }
            var place = Somewhere();
            switch (Random.Next(30))
            {
                case < 9:
                    if (place.Person < 0) return "nothing";
                    for (var n = Random.Next(1, 4); n > 0; n--) await RespondAsync(place, Lately(), Random.Next(6) != 0);
                    return "responses";
                case < 13:
                    if (place.Person < 0) return "nothing";
                    // Claude writes its file up to half an hour after it has asked.
                    var at = Now.AddMinutes(-Random.Next(30)).AddMilliseconds(-1);
                    if (at > place.Agreed && place.SignedIn) await LinkAsync(place, place.Person, "open", at);
                    await ReadingAsync(place, at, _percent += Random.NextDouble() * 2);
                    return "a snapshot";
                case 13:
                    if (place.Person < 0) return "nothing";
                    await ReadingAsync(place, Lately(), _percent, Any([ClaudeQuotaSources.T3ProviderLog, ClaudeQuotaSources.TranscriptLimitEvent, ClaudeQuotaSources.DesktopPlanHistory]), Random.Next(4) != 0);
                    return "another reading";
                case < 16:
                    // Another account. The login before ends at the last moment that agreed with it.
                    var next = Random.Next(_people.Length);
                    var from = Now.AddMilliseconds(-Random.Next(1, 200));
                    if (place.Person < 0 || next == place.Person || from <= place.Agreed) return "nothing";
                    var (before, agreed) = (place.Person, place.Agreed);
                    await LinkAsync(place, next, "open", from);
                    await LinkAsync(place, before, "close", agreed);
                    place.NextPlan = Now.AddMinutes(Random.Next(300));
                    await RunBeginsAsync(place, null);
                    return "another login";
                case 16:
                    if (Places.FirstOrDefault(other => !other.Known) is not { } fresh) return "nothing";
                    await RootAsync(fresh);
                    return $"directory {fresh.Name}";
                case < 19:
                    // It may have been there for a while when somebody signs in, or be one that nobody is signed in to now.
                    if (Places.FirstOrDefault(other => other.Known && other.Person < 0) is not { } first) return "nothing";
                    first.SignedIn = Random.Next(2) == 0;
                    await LinkAsync(first, Random.Next(3), "open", Now.AddMinutes(-Random.Next(1, Random.Next(2) == 0 ? 60 : 12_000)), "session_owner");
                    if (Random.Next(2) == 0) await PlanAsync(first, Lately());
                    first.NextPlan = Now.AddHours(Random.Next(30));
                    await RunBeginsAsync(first, null);
                    return $"the first login of {first.Name}";
                case 19:
                    if (place.Person < 0) return "nothing";
                    place.Plan = Any(["team", "pro", "max"]);
                    await PlanAsync(place, Random.Next(3) == 0 ? Now.AddHours(-Random.Next(1, 70)) : Lately());
                    return "another plan";
                case 20:
                    place.SignedIn = !place.SignedIn;
                    return "a sign-out";
                case 21:
                    if (place.Person < 0) return "nothing";
                    await RunBeginsAsync(place, null);
                    return "another run";
                case 22:
                    var some = await AnyAsync("message_key", "cc_messages");
                    await RunAsync("UPDATE cc_messages SET output_tokens=output_tokens+7 WHERE message_key=$key;", ("$key", some));
                    await LineAsync(some, await ScalarAsync($"SELECT source_path FROM cc_messages WHERE message_key='{some}';") as string ?? "");
                    return "a completed response";
                case 23:
                    // A session that is resumed takes its lines along to another file.
                    await RunAsync("""
                        INSERT OR IGNORE INTO cc_message_sources(message_key,source_path,root_path,session_id,observed_at,owner_account,owner_organization,owner_seq,owner_rejected,origin,first_seen_at)
                        SELECT message_key,$copy,$root,session_id,observed_at,$account,$org,1,$rejected,'scan',$stamp FROM cc_messages ORDER BY rowid DESC LIMIT 4;
                        INSERT OR IGNORE INTO cc_owner_segments(path,seq,root_path,session_id,owner_account,owner_organization,starts_at,recorded_at) VALUES($copy,1,$root,$session,$account,$org,NULL,$stamp);
                        """, ("$copy", place.Copy), ("$root", place.Root), ("$session", Random.Next(2) == 0 ? place.Session : "resumed"), ("$account", _people[Random.Next(3)].Account[..16]),
                        ("$org", _people[Random.Next(3)].Org[..16]), ("$rejected", Random.Next(4) == 0 ? 1 : 0), ("$stamp", Stamp));
                    return "a resumed session";
                case 24:
                    var late = await ListAsync("SELECT message_key FROM cc_messages WHERE message_key NOT IN (SELECT message_key FROM cc_message_attribution);");
                    foreach (var key in late) await SettleAsync(key, (long)(await ScalarAsync($"SELECT is_sidechain FROM cc_messages WHERE message_key='{key}';"))! == 1, Math.Max(place.Owner, 0));
                    return "accounts that were still to come";
                case < 27:
                    var call = $"side-{++_number}";
                    // There is only one of a conversation at a moment.
                    await RunAsync("INSERT OR IGNORE INTO cc_side_calls(call_key,root_kind,session_key,observed_at,plugin,source,model,recorded_at) VALUES($key,'t3',$session,$at,'cache-keepwarm','spec','claude-opus-5-6',$stamp);",
                        ("$key", call), ("$session", ClaudeQuotaSignalKeys.ShortHash(place.Session)), ("$at", Time(Lately())), ("$stamp", Stamp));
                    if (Random.Next(5) != 0 && await ScalarAsync($"SELECT 1 FROM cc_side_calls WHERE call_key='{call}';") is not null)
                        await DecideAsync(call, Math.Max(place.Person, 0));
                    return "a side call";
                case 27:
                    await DecideAsync(await AnyAsync("observation_key", "cc_quota_observations"), Random.Next(3), Random.Next(3) == 0 ? "phase_conflict" : null);
                    return "another decision";
                case 28:
                    if (_back > TimeSpan.Zero) return "nothing";
                    Now -= _back = TimeSpan.FromMinutes(Random.Next(1, 200));
                    return "a clock that is set back";
                default:
                    await RunAsync("INSERT INTO cc_meta(key,value) VALUES('setting.desktop_account_labels',$json) ON CONFLICT(key) DO UPDATE SET value=excluded.value;",
                        ("$json", JsonSerializer.Serialize(_people.Take(3).DistinctBy(person => person.Account).ToDictionary(person => person.Account, _ => Any(["school", "personal"])))));
                    return "names for the accounts";
            }
        }
    }
}
