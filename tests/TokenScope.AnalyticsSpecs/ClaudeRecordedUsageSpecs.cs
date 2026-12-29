using System.Text.Json;
using TokenScope.Core.ClaudeCode;

/// <summary>
/// What an account has used in the last day is added up from evidence in memory. Whatever is stored, completed or taken
/// back in between, it must be the evidence that reading all of it finds at the same moment.
/// </summary>
internal static class ClaudeRecordedUsageSpecs
{
    // The last reference for prices. Nothing priced by it was known before.
    // The newest price these histories use. What was asked before it was recorded is never answered from memory.
    private static readonly DateTimeOffset Priced = ClaudeModelPricing.ReferenceFor("claude-sonnet-5-6").RecordedAt;
    // Shortly before that, and two nights with nothing special about them.
    private static readonly DateTimeOffset[] Starts = [Priced.AddMinutes(-25), Priced.AddDays(2).AddMilliseconds(250), new(2027, 3, 14, 6, 30, 0, 999, TimeSpan.Zero)];
    private static readonly string[] Models =
        ["claude-opus-5-6", "claude-opus-5-6", "claude-opus-5-5", "claude-sonnet-5-6", "claude-fable-5-2", "some-model", "deepseek-v4.1-flash"];

    private static void Expect(bool condition, string message) => ClaudePageBookSpecs.Expect(condition, message);
    private static void ExpectSame(string what, string kept, string whole) => ClaudePageBookSpecs.ExpectSame(what, kept, whole);

    public static async Task RandomHistoriesAsync()
    {
        var (steps, kept, followed) = (0, 0, 0);
        await RandomSeeds.RunAsync("Claude usage of the last day", 6, async seed =>
        {
            await using var world = await World.CreateAsync(seed);
            await world.FillAsync();
            await world.CompareAsync($"seed {seed}, first read");
            for (var step = 1; step <= 150; step++)
            {
                var (before, held) = (world.Book.Counts, world.Held);
                var (what, followable) = await world.ChangeAsync();
                if (world.Random.Next(4) != 0) world.Now += TimeSpan.FromTicks(world.Random.NextInt64(1, TimeSpan.TicksPerSecond * 90));
                await world.CompareAsync($"seed {seed}, step {step}, after {what}");
                var again = world.Book.Counts.Usage != before.Usage;
                Expect(!(followable && held && world.Patient && again), $"seed {seed}, step {step}: {what} read all of the usage.");
                Interlocked.Increment(ref steps);
                if (held && !again) Interlocked.Increment(ref followed);
            }
            Interlocked.Add(ref kept, world.Kept);
        });
        Expect(kept > steps * 0.6 && followed > steps * 0.6, $"Of {steps} steps {followed} were followed and {kept} answered from memory.");
        Console.WriteLine($"PASS the last day's usage from memory equals one from all evidence ({steps} steps, {followed} followed, {kept} answers from memory)");
    }

    // A long conversation whose children have no owner of their own.
    public static async Task OneResponseCostsOneResponseAsync()
    {
        await using var world = await World.CreateAsync(2, most: 5_000);
        await world.RunAsync("BEGIN;");
        await world.FillAsync(0);
        for (var n = 0; n < 4_000; n++) await world.StoreAsync(n % 4, world.Now.AddSeconds(-20 * (4_000 - n)), plain: true);
        await world.RunAsync("COMMIT;");
        await world.CompareAsync("a long day");
        async Task Costs(string what, int most)
        {
            world.Now += TimeSpan.FromSeconds(1);
            var before = world.Book.Counts;
            await world.CompareAsync(what);
            var after = world.Book.Counts;
            Expect(world.Held && after.Usage == before.Usage && after.Rows - before.Rows <= most, $"{what}: {after.Rows - before.Rows} rows were read, {before}, then {after}.");
        }
        await world.CompareAsync("nothing new");
        await world.StoreAsync(0, world.Now.AddMilliseconds(-1), plain: true);
        await Costs("one response", 36);
        await world.OwnerAsync(0, world.Now.AddMilliseconds(-1));
        await Costs("a new segment of the file all children wait for", 36);
        await world.StoreAsync(3, world.Now.AddMilliseconds(-1), plain: true);
        await Costs("one response of a child", 36);
        await world.SignalAsync();
        await Costs("one quota reading", 40);
        Console.WriteLine("PASS one new response costs the last day's usage one response, however many wait for the same file");
    }

    public static async Task UnreadableEvidenceIsLeftToTheOriginalAsync()
    {
        await using var world = await World.CreateAsync(3, most: 5_000);
        await world.FillAsync();
        await world.CompareAsync("at first");
        Expect(world.Held, "The usage is not kept.");

        // Without its guards the quota evidence could change unnoticed.
        await world.RunAsync("DROP TRIGGER cc_page_quota_claude_signal_decisions_insert;");
        await world.CompareAsync("without a guard", from: 0);
        Expect(!world.Held, "The usage is kept without its guards.");
        await world.Quota.InitializeAsync();
        await world.BindAsync();
        await world.CompareAsync("with its guard again");
        Expect(world.Held, "The usage is not kept again.");

        // What cannot be read is no reason to give up the ledger, and is not tried again for the same logins.
        await world.SignalAsync(details: "{");
        var before = world.Book.Counts;
        for (var n = 0; n < 3; n++)
        {
            world.Now += TimeSpan.FromSeconds(1);
            await world.StoreAsync(0, world.Now.AddMilliseconds(-1), plain: true);
            await world.CompareAsync("with a reading that is no JSON", from: 0);
        }
        var after = world.Book.Counts;
        Expect(!world.Held && (after.Built, after.Unkept, after.Usage) == (before.Built, before.Unkept, before.Usage), $"An unreadable reading: {before}, then {after}.");

        // Half an update is worse than none.
        world.Failing = true;
        await world.StoreAsync(0, world.Now.AddMilliseconds(-1), plain: true);
        Expect(await world.Book.OpenAsync(world.Now, null, default) is null, "There is an answer although something failed on the way.");
        world.Failing = false;
        await world.CompareAsync("after a failure", from: 0);
        Expect(world.Book.Counts.Built == after.Built + 1, $"What was read halfway is still in use: {after}, then {world.Book.Counts}.");
        Console.WriteLine("PASS evidence that cannot be followed or read leaves the last day's usage to the original");
    }

    /// <summary>Real transcripts, sign-in files and provider logs, stored by the application itself.</summary>
    public static async Task AsTheApplicationStoresItAsync()
    {
        var files = await ClaudeForecastNativeSpecs.Source.CreateAsync();
        var book = new ClaudePageBook(files.Store.DatabasePath, logins: () => files.Signals.Store.ForecastBindings);
        try
        {
            await files.WriteMeterAsync();
            await files.ApplyAsync(17);
            await files.Signals.RunOnceAsync();
            var kept = new ClaudeCodeAnalyticsService(files.Store, () => new ClaudeCodeCollectorStatus("ready", [], 0, files.At, files.At, 0, null), files.Desktop)
                { QuotaSource = () => files.Signals, Book = book };
            async Task SameAsync(string when)
            {
                // Later than the last thing that was recorded.
                await Task.Delay(5);
                var now = DateTimeOffset.UtcNow;
                var overview = await kept.GetOverviewAsync(now, default, files.Account, "UTC", "24h");
                ExpectSame(when, JsonSerializer.Serialize(overview), JsonSerializer.Serialize(await files.Analytics.GetOverviewAsync(now, default, files.Account, "UTC", "24h")));
                Expect(overview.AccountModels.Single(row => row.AccountKey == files.Account).Recorded24h is { Models.Count: > 0 }, when + ": there is no usage of the last day.");
                using var lease = await book.OpenAsync(now, null, default);
                Expect(lease?.Usage?.At(now) is not null, when + ": the usage is not kept.");
            }
            // Some number that is another one for nearly every other epoch.
            Task<long> EpochAsync() => files.CountAsync("""
                WITH RECURSIVE n(at) AS (SELECT 1 UNION ALL SELECT at+1 FROM n WHERE at<32)
                SELECT SUM(at*at*unicode(substr(value,at,1))) FROM n, cc_meta WHERE key='page.ledger_epoch';
                """);
            await SameAsync("at first");
            var epoch = await EpochAsync();
            var context = new ClaudeReadContext(files.Projects, null, true);
            for (var round = 1; round <= 6; round++)
            {
                var owner = new ClaudeTranscriptRecord(ClaudeTranscriptKind.SessionOwner, "session", null)
                {
                    OwnerAccount = ClaudeCodeTranscriptParser.OwnerHash(files.Actor), OwnerOrganization = ClaudeCodeTranscriptParser.OwnerHash(files.Organization)
                };
                var response = new ClaudeTranscriptRecord(ClaudeTranscriptKind.Usage, "session", files.At.AddMinutes(round))
                {
                    MessageKey = $"response-{round}", RecordUuid = $"line-{round}", Model = Models[round], Speed = "standard", InputTokens = 5 * round, OutputTokens = 2
                };
                await files.Store.ApplyAsync(Path.Combine(files.Projects, "session.jsonl"), "session", "fixture", false,
                    [owner, response, response with { RecordUuid = $"line-{round}-b", OutputTokens = 40 }], 100 + round, 100 + round, files.At, context, default);
                await files.Store.RefreshAttributionAsync(new ClaudeAttributionOptions(false), 100, default);
                await SameAsync($"round {round}, a response");
                files.WriteSnapshot(files.Actor, files.Organization, files.At.AddMinutes(round), 5.1 + round);
                await files.Signals.RunOnceAsync();
                await SameAsync($"round {round}, a quota reading");
            }
            Expect(epoch > 0 && await EpochAsync() == epoch, "Storing transcripts and readings set off a guard.");
            Expect(book.Counts is { Built: 1, Usage: 1, Unkept: 0 }, $"The application itself made the page read everything again: {book.Counts}.");
        }
        finally
        {
            await book.CloseAsync();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(files.Root, recursive: true);
        }
        Console.WriteLine("PASS the last day's usage follows what the application stores without reading it again");
    }

    private sealed class World : ClaudeLedgerWorld
    {
        private sealed record Transcript(string Path, string Root, string Instance, string Session, string? Parent);

        private static readonly string[] Instances = ["one", "two"];
        // Another program may do any of this. $n is some number, $any the time of something.
        private static readonly string[] Elsewhere = Foreign();

        private readonly Transcript[] _files;
        // Complete keys. Nobody ever signed in with the last of each.
        private readonly string[] _accounts, _orgs;
        private readonly Dictionary<string, (string Account, string Org)> _login = [];
        private ClaudeQuotaSignalStore.NativeBindings? _bindings;
        private bool _ahead;
        private TimeSpan _back;
        // The latest of all times written so far.
        private string _written = ClaudeLedgerWorld.Time(Priced);
        private int _number;

        public ClaudeQuotaSignalStore Quota { get; }
        public ClaudePageBook Book { get; }
        /// <summary>Something fails while the book is reading.</summary>
        public bool Failing { get; set; }
        /// <summary>Whether what is new is never so much that reading everything is no slower.</summary>
        public bool Patient { get; }
        /// <summary>Whether the usage was in memory at the last comparison, and how many answers came from it.</summary>
        public bool Held { get; private set; }
        public int Kept { get; private set; }

        private World(int seed, int? most) : base(seed, Starts[seed % Starts.Length])
        {
            Patient = most is not null || Random.Next(4) != 0;
            Quota = new(Store.DatabasePath);
            Book = new(Store.DatabasePath, null, () => Failing ? throw new InvalidOperationException("The logins cannot be read.") : _bindings,
                most ?? (Patient ? 5_000 : Random.Next(4, 40)));
            string Key() => Convert.ToHexString([.. NextGuid().ToByteArray(), .. NextGuid().ToByteArray()]).ToLowerInvariant();
            (_accounts, _orgs) = ([Key(), Key(), Key()], [Key(), Key(), Key()]);
            var files = new List<Transcript>();
            foreach (var instance in Instances)
            {
                var (root, session) = ($@"C:\roots\{instance}", NextGuid().ToString("D"));
                files.Add(new($@"{root}\parent.jsonl", root, instance, session, null));
                files.Add(new($@"{root}\other.jsonl", root, instance, NextGuid().ToString("D"), null));
                for (var n = 0; n < 2; n++) files.Add(new($@"{root}\child{n}.jsonl", root, instance, session, files[^(n + 2)].Path));
            }
            files.Add(new(@"C:\elsewhere\file.jsonl", @"C:\elsewhere", Instances[0], NextGuid().ToString("D"), null));
            _files = [.. files];
            // One person with two directories, or two persons.
            foreach (var instance in Instances) _login[instance] = (_accounts[Random.Next(2)], _orgs[Random.Next(2)]);
        }

        public static async Task<World> CreateAsync(int seed, int? most = null)
        {
            var world = new World(seed, most);
            await world.Store.InitializeAsync();
            await world.Quota.InitializeAsync();
            await world.OpenAsync();
            // These tables refuse changes by themselves. Somebody who wants to make one takes that away.
            foreach (var name in await world.ListAsync("SELECT name FROM sqlite_schema WHERE type='trigger' AND sql LIKE '%is append-only%' AND name NOT LIKE 'cc_corrections%';"))
                await world.RunAsync($"DROP TRIGGER {name};");
            return world;
        }

        public override async ValueTask DisposeAsync()
        {
            await Book.CloseAsync();
            await base.DisposeAsync();
        }

        /// <param name="from">So many of the answers have to come from memory.</param>
        public async Task CompareAsync(string when, int from = -1)
        {
            using var lease = await Book.OpenAsync(Now.AddMilliseconds(-Random.Next(0, 40)), null, default);
            Expect(lease is not null, when + ": the ledger is not kept.");
            Held = lease!.Usage is not null;
            Expect(from == 0 || Held == _bindings is not null, $"{when}: the usage is {(Held ? "" : "not ")}kept.");
            if (lease.Usage?.At(Now) is not null) Kept++;
            else Expect(!Held || string.CompareOrdinal(ClaudeLedgerWorld.Time(Now), _written) <= 0, $"{when}: at {Now:O} everything lies in the past, and yet there is no answer from memory.");
            // Now, and sometimes a moment that has passed.
            foreach (var at in Random.Next(4) == 0 ? new[] { Now, Now.AddSeconds(-Random.Next(4 * 3600)) } : [Now])
                if (lease.Usage?.At(at) is { } kept)
                    ExpectSame($"{when} at {at:O}", Text(kept, at), Text(await Quota.ReadUsageAsync(_bindings!, at, default), at));
        }

        // What a page adds up of it.
        private static string Text(ClaudeQuotaSignalStore.UsageEvidence evidence, DateTimeOffset now)
        {
            bool IsToday(DateTimeOffset at) => at >= now.AddHours(-24) && at < now;
            return JsonSerializer.Serialize(new
            {
                evidence.People, Side = evidence.Side.Where(call => IsToday(call.At)), Calls = evidence.Calls.Where(call => IsToday(call.At)),
                Observations = evidence.Observations.Where(reading => IsToday(reading.Fact.At))
            });
        }

        private new string Time(DateTimeOffset at)
        {
            var text = ClaudeLedgerWorld.Time(at);
            if (string.CompareOrdinal(text, _written) > 0) _written = text;
            return text;
        }

        // When something was recorded: just now, or a little later than now by a clock that is ahead.
        private string Stamp => Time(_ahead ? Now.AddSeconds(Random.Next(1, 60)) : Now.AddMilliseconds(-Random.Next(0, 3_000)));
        private DateTimeOffset Moment() => Now - (Random.Next(5) == 0 ? TimeSpan.FromMilliseconds(86_400_000 + Random.Next(-2, 3)) : TimeSpan.FromSeconds(Random.Next(26 * 3600)));
        private (string Account, string Org) Login(string instance) => Random.Next(8) == 0 ? (Any(_accounts), Any(_orgs)) : _login[instance];
        private static string Short(string key) => key[..10];

        public async Task FillAsync(int responses = 60)
        {
            foreach (var instance in Instances)
            {
                await RunAsync("INSERT INTO cc_instance_roots(root_path,instance_ids,first_seen_at,last_seen_at) VALUES($root,$instance,$at,$at);",
                    ("$root", $@"C:\roots\{instance}"), ("$instance", instance), ("$at", Time(Now.AddDays(-3))));
                await LinkAsync(instance, _login[instance], "open", Now.AddDays(-2));
                await PlanAsync(instance, Now.AddDays(-2).AddHours(1));
            }
            for (var n = 0; n < _files.Length; n++) if (_files[n].Parent is null) await OwnerAsync(n, Now.AddHours(-30), usual: true);
            for (var n = 0; n < responses; n++) await StoreAsync(Random.Next(_files.Length), Moment());
            for (var n = 0; n < responses / 3; n++) await SignalAsync();
            for (var n = 0; n < responses / 8; n++) await SideAsync();
            await BindAsync();
        }

        /// <summary>The logins as they are. Not the same object as before, even if nothing is new.</summary>
        public Task BindAsync(bool collision = false)
        {
            var identities = new ClaudeQuotaIdentities();
            foreach (var key in _accounts[..2]) identities.Register(ClaudeIdentityKind.Account, key);
            foreach (var key in _orgs[..2]) identities.Register(ClaudeIdentityKind.Organization, key);
            // Another account that begins with the same digits: neither can be told by them any more.
            if (collision) identities.Register(ClaudeIdentityKind.Account, Short(_accounts[0]) + new string('0', 54));
            _bindings = new(identities.Freeze(), [.. Instances.Select(name => new ClaudeQuotaSignalStore.NativeLogin(name, Short(_login[name].Account), Short(_login[name].Org)))], null);
            return Task.CompletedTask;
        }

        private Task LinkAsync(string instance, (string Account, string Org) login, string action, DateTimeOffset at) => RunAsync("""
            INSERT OR IGNORE INTO claude_instance_account_links(instance,account_key,org_key,action,at,evidence,rule_version,recorded_at)
            VALUES($instance,$account,$org,$action,$at,'spec','2',$stamp);
            """, ("$instance", instance), ("$account", Short(login.Account)), ("$org", Short(login.Org)), ("$action", action), ("$at", Time(at)), ("$stamp", Stamp));

        /// <summary>A record that says whose the file is from here on. Without a time it has not begun yet.</summary>
        public async Task OwnerAsync(int file, DateTimeOffset? at, bool usual = false)
        {
            var (account, org) = usual ? _login[_files[file].Instance] : Login(_files[file].Instance);
            await RunAsync("""
                INSERT INTO cc_owner_segments(path,seq,root_path,session_id,owner_account,owner_organization,starts_at,recorded_at)
                SELECT $path,COALESCE(MAX(seq),0)+1,$root,$session,$account,$org,$at,$stamp FROM cc_owner_segments WHERE path=$path;
                """, ("$path", _files[file].Path), ("$root", _files[file].Root), ("$session", _files[file].Session), ("$account", account[..16]), ("$org", org[..16]),
                ("$at", at is { } time ? Time(time) : null), ("$stamp", Stamp));
        }

        /// <summary>A response as a transcript is stored: with its file, its numbers and usually its account.</summary>
        public async Task<string> StoreAsync(int file, DateTimeOffset at, bool plain = false)
        {
            var key = $"msg_{++_number}";
            if (plain || Random.Next(5) != 0)
                await RunAsync("UPDATE cc_owner_segments SET starts_at=$at WHERE path=$path AND starts_at IS NULL;", ("$at", Time(at)), ("$path", _files[file].Path));
            await RunAsync("""
                INSERT INTO cc_messages(message_key,session_id,observed_at,model,input_tokens,output_tokens,cache_write_5m_tokens,cache_write_1h_tokens,
                    cache_read_tokens,is_sidechain,speed,source_path) VALUES($key,$session,$at,$model,$input,$output,$five,$hour,$read,$side,$speed,$path);
                """, ("$key", key), ("$session", _files[file].Session), ("$at", Time(at)), ("$model", Any(Models)), ("$input", Random.Next(40)), ("$output", Random.Next(100, 900)),
                ("$five", Random.Next(200)), ("$hour", Random.Next(300)), ("$read", Random.Next(20_000)), ("$side", _files[file].Parent is null ? 0 : 1),
                ("$speed", Random.Next(6) switch { 0 => "fast", 1 => null, _ => "standard" }), ("$path", _files[file].Path));
            if (plain || Random.Next(15) != 0) await SourceAsync(key, file, plain);
            if (!plain && Random.Next(3) == 0) await CopyAsync(key, file, Random.Next(1, 100));
            if (plain || Random.Next(15) != 0) await CopyAsync(key, file, 0, plain);
            if (plain || Random.Next(5) != 0) await SettleAsync(key);
            return key;
        }

        // Another file it stands in. The conversation of the response need not be the one of that file.
        private Task SourceAsync(string key, int file, bool plain = false) => RunAsync("""
            INSERT OR IGNORE INTO cc_message_sources(message_key,source_path,root_path,session_id,is_subagent,parent_path,observed_at,owner_account,
                owner_organization,owner_seq,owner_conflict,owner_rejected,origin,first_seen_at)
            SELECT m.message_key,$path,$root,m.session_id,$child,$parent,m.observed_at,o.owner_account,o.owner_organization,IFNULL(o.seq,0),$conflict,$rejected,'scan',$stamp
            FROM cc_messages m LEFT JOIN cc_owner_segments o ON $owned AND o.path=$path AND o.seq=(SELECT MAX(seq) FROM cc_owner_segments WHERE path=$path)
            WHERE m.message_key=$key;
            """, ("$key", key), ("$path", _files[file].Path), ("$root", _files[file].Root), ("$child", _files[file].Parent is null ? 0 : 1), ("$parent", _files[file].Parent),
            ("$owned", plain || Random.Next(8) != 0 ? 1 : 0), ("$conflict", !plain && Random.Next(15) == 0 ? 1 : 0), ("$rejected", !plain && Random.Next(15) == 0 ? 1 : 0), ("$stamp", Stamp));

        // The numbers a line of the response has given.
        private Task CopyAsync(string key, int file, int less, bool plain = false) => RunAsync("""
            INSERT OR IGNORE INTO cc_message_observations(message_key,source_path,input_tokens,output_tokens,cache_write_5m_tokens,cache_write_1h_tokens,
                cache_read_tokens,web_search_requests,model,origin,first_seen_at,accepted)
            SELECT message_key,$path,input_tokens,MAX(0,output_tokens-$less),cache_write_5m_tokens,cache_write_1h_tokens,cache_read_tokens,web_search_requests,model,
                $origin,$stamp,$accepted FROM cc_messages WHERE message_key=$key;
            """, ("$key", key), ("$path", _files[file].Path), ("$less", less), ("$origin", Random.Next(8) == 0 ? "stored-before-provenance" : "scan"), ("$stamp", Stamp),
            ("$accepted", plain ? 1 : Random.Next(8) switch { 0 => null, 1 => 0, _ => 1 }));

        /// <summary>Who a response is from, decided and stored in one go. Mostly what its file or that of its parent says.</summary>
        private async Task SettleAsync(string key)
        {
            var own = await ScalarAsync($"SELECT owner_account FROM cc_message_sources WHERE message_key='{key}' AND owner_account IS NOT NULL LIMIT 1;") as string;
            var parent = await ScalarAsync($"""
                SELECT a.owner_account FROM cc_message_sources s JOIN cc_messages m USING(message_key) JOIN cc_owner_segments a ON a.path=s.parent_path AND a.starts_at<=m.observed_at
                WHERE s.message_key='{key}' ORDER BY a.starts_at DESC, a.seq DESC LIMIT 1;
                """) as string;
            var (account, evidence) = Random.Next(7) == 0 ? (Any(_accounts)[..16], Any(["session-owner", "session-owner-parent", "desktop"]))
                : own is not null ? (own, "session-owner") : parent is not null ? (parent, "session-owner-parent") : (null, "none");
            await RunAsync("""
                SAVEPOINT account;
                INSERT INTO cc_attribution_decisions(message_key,account,evidence,rules,decided_at) VALUES($key,$account,$evidence,'3',$stamp);
                INSERT INTO cc_message_attribution(message_key,account,evidence,decision_id,rules,updated_at) VALUES($key,$account,$evidence,last_insert_rowid(),'3',$stamp)
                ON CONFLICT(message_key) DO UPDATE SET account=excluded.account, evidence=excluded.evidence, decision_id=excluded.decision_id, updated_at=excluded.updated_at;
                RELEASE account;
                """, ("$key", key), ("$account", account), ("$evidence", evidence), ("$stamp", Stamp));
        }

        private async Task DecideAsync(string key, string instance)
        {
            var (account, org) = Login(instance);
            var refused = Random.Next(6) == 0;
            await RunAsync("""
                INSERT INTO claude_signal_decisions(event_key,account_key,org_key,basis,reason,series_check,rule_version,recorded_at) VALUES($key,$account,$org,'spec',$reason,'spec','2',$stamp);
                """, ("$key", key), ("$account", refused ? null : Short(account)), ("$org", refused ? null : Short(org)), ("$reason", refused ? "phase_conflict" : null), ("$stamp", Stamp));
        }

        private async Task ObserveAsync(string key, string source, string? channel, DateTimeOffset at, string? plan, string? tier, string? details) => await RunAsync("""
            INSERT INTO cc_quota_observations(observation_key,source,source_record_id,observed_at,observed_at_raw,ingested_at,instance,account_basis,account_check,plan_type,
                rate_limit_tier,event_status,event_limit_type,extra_json,content_hash)
            VALUES($key,$source,'0123456789',$at,'',$stamp,$channel,'spec',$check,$plan,$tier,$status,$type,$details,'');
            """, ("$key", key), ("$source", source), ("$at", Time(at)), ("$stamp", Stamp), ("$channel", channel), ("$check", Random.Next(12) == 0 ? "account_conflict" : null),
            ("$plan", plan), ("$tier", tier), ("$status", Random.Next(9) == 0 ? "rejected" : "allowed"), ("$type", Any(["five_hour", "seven_day", "other"])), ("$details", details));

        private async Task PlanAsync(string instance, DateTimeOffset at, string plan = "team")
        {
            var key = $"signal-{++_number}";
            await ObserveAsync(key, ClaudeQuotaSources.ClaudeConfigProfile, "t3:" + instance, at, plan, "tier", null);
            await DecideAsync(key, instance);
        }

        /// <summary>What Claude says is left of the limits, and whose limits these are taken to be.</summary>
        public async Task SignalAsync(string? details = null)
        {
            var given = details is not null;
            var (instance, key, at) = (Any(Instances), $"signal-{++_number}", given ? Now.AddMilliseconds(-1) : Moment());
            var source = given ? ClaudeQuotaSources.ClaudeConfigCache : Any([ClaudeQuotaSources.ClaudeConfigCache, ClaudeQuotaSources.ClaudeConfigCache,
                ClaudeQuotaSources.T3ProviderLog, ClaudeQuotaSources.T3ProviderLog, ClaudeQuotaSources.DesktopPlanHistory, ClaudeQuotaSources.TranscriptLimitEvent, "unknown"]);
            var channel = source == ClaudeQuotaSources.ClaudeConfigCache ? "t3:" + instance : source == ClaudeQuotaSources.T3ProviderLog ? instance : null;
            details ??= """{"weekly_scoped_shares":[{"limit_index":2,"allowance_percent_of_weekly":50,"used_percent_of_weekly":7}],"seven_day_breakdown":{"rows":[{"key":"code","percent_of_limit":3.5}]}}""";
            await ObserveAsync(key, source, channel, at, Random.Next(6) == 0 ? "pro" : "team", "tier", details);
            for (var n = Random.Next(1, 4); n > 0; n--)
                await RunAsync("""
                    INSERT INTO cc_quota_readings(reading_key,observation_key,source,observed_at,window_key,limit_scope,scope_model,used_percent,value_scale,rounding,
                        resolution_points,resets_at,resets_at_raw,window_status,is_active,extra_json)
                    VALUES($reading,$key,$source,$at,'spec',$scope,$model,$percent,'percent','floor',$step,$reset,$raw,$status,$active,'{"limit_index":2}');
                    """, ("$reading", $"{key}-{n}"), ("$key", key), ("$source", source), ("$at", Time(at)), ("$scope", given ? ClaudeQuotaScopes.FiveHour : Any([ClaudeQuotaScopes.FiveHour, ClaudeQuotaScopes.FiveHour,
                    ClaudeQuotaScopes.WeeklyAll, ClaudeQuotaScopes.WeeklyScoped, ClaudeQuotaScopes.ChatWindow])), ("$model", Random.Next(2) == 0 ? "Fable" : null),
                    ("$percent", Random.Next(12) == 0 ? null : Random.Next(100)), ("$step", 1.0), ("$reset", ClaudeLedgerWorld.Time(new DateTimeOffset(at.Date, TimeSpan.Zero).AddDays(1))), ("$raw", null),
                    ("$status", Random.Next(12) == 0 ? "rejected" : null), ("$active", Random.Next(4) switch { 0 => 0, 1 => null, _ => 1 }));
            if (Random.Next(8) != 0) await DecideAsync(key, instance);
        }

        // A call beside a conversation, mostly one that keeps its cache warm.
        private async Task SideAsync()
        {
            var (file, key) = (Any(_files), $"side-{++_number}");
            await RunAsync("""
                INSERT OR IGNORE INTO cc_side_calls(call_key,root_kind,session_key,observed_at,plugin,source,model,recorded_at) VALUES($key,'t3',$session,$at,$plugin,'spec',$model,$stamp);
                """, ("$key", key), ("$session", ClaudeQuotaSignalKeys.ShortHash(file.Session)), ("$at", Time(Moment())), ("$plugin", Random.Next(5) == 0 ? null : "cache-keepwarm"),
                ("$model", Any(Models)), ("$stamp", Random.Next(10) == 0 ? null : Stamp));
            if (Random.Next(8) != 0) await DecideAsync(key, file.Instance);
        }

        /// <summary>Something happens. Tells what, and whether it must not cost a read of all the usage.</summary>
        public async Task<(string What, bool Followable)> ChangeAsync()
        {
            var some = await AnyAsync("message_key", "cc_messages");
            var (file, instance) = (Random.Next(_files.Length), Any(Instances));
            if (_back > TimeSpan.Zero && Random.Next(3) == 0)
            {
                (Now, _back) = (Now + _back, TimeSpan.Zero);
                return ("a clock that is right again", true);
            }
            switch (Random.Next(50))
            {
                case < 8:
                    for (var n = Random.Next(1, 4); n > 0; n--) await StoreAsync(file, Now.AddMilliseconds(-Random.Next(0, 4_000)));
                    return ("new responses", true);
                case < 10:
                    await StoreAsync(file, Moment());
                    return ("a late response", true);
                case < 13:
                    await RunAsync("UPDATE cc_messages SET output_tokens=output_tokens+$n WHERE message_key=$key;", ("$n", Random.Next(1, 500)), ("$key", some));
                    if (Random.Next(4) != 0) await CopyAsync(some, file, 0);
                    return ("a completed response", true);
                case 13:
                    await CopyAsync(some, file, Random.Next(100));
                    return ("other numbers for a response", true);
                case 14:
                    await RunAsync("UPDATE cc_messages SET model=$model, is_sidechain=$side WHERE message_key=$key;", ("$model", Any(Models)), ("$side", Random.Next(2)), ("$key", some));
                    return ("a corrected model", true);
                case < 17:
                    await SourceAsync(some, file);
                    return ("another file with the same response", true);
                case < 19:
                    await RunAsync(Any([
                        "UPDATE cc_message_sources SET owner_conflict=1-owner_conflict WHERE message_key=$key;",
                        "UPDATE cc_message_sources SET owner_rejected=1-owner_rejected WHERE message_key=$key;",
                        "UPDATE cc_message_sources SET parent_path=$path WHERE message_key=$key;",
                        "UPDATE cc_message_sources SET session_id='another' WHERE message_key=$key;",
                        "UPDATE cc_message_sources SET first_seen_at=$stamp WHERE message_key=$key;",
                        "UPDATE cc_message_sources SET owner_account=NULL, owner_organization=NULL, owner_seq=0 WHERE message_key=$key;",
                        """
                        UPDATE cc_message_sources AS s SET (owner_account,owner_organization,owner_seq)=(SELECT o.owner_account,o.owner_organization,o.seq FROM cc_owner_segments o
                        WHERE o.path=s.source_path ORDER BY o.seq DESC LIMIT 1) WHERE message_key=$key AND EXISTS (SELECT 1 FROM cc_owner_segments o WHERE o.path=s.source_path);
                        """]), ("$key", some), ("$path", Any(_files).Path), ("$stamp", Stamp));
                    return ("a line that says more about its file", true);
                case < 22:
                    await OwnerAsync(file, Random.Next(3) switch { 0 => null, 1 => Moment(), _ => Now.AddMilliseconds(-Random.Next(0, 4_000)) });
                    return ("another owner of a file", true);
                case < 24:
                    await RunAsync("UPDATE cc_owner_segments SET starts_at=$at WHERE rowid=(SELECT rowid FROM cc_owner_segments WHERE starts_at IS NULL ORDER BY random() LIMIT 1);", ("$at", Time(Moment())));
                    return ("a segment that begins", true);
                case < 27:
                    await SettleAsync(some);
                    return ("an account for a response", true);
                case < 30:
                    for (var n = Random.Next(1, 4); n > 0; n--) await SignalAsync();
                    return ("quota readings", true);
                case 30:
                    var signal = await AnyAsync("event_key", "claude_signal_decisions");
                    await DecideAsync(signal, instance);
                    return ("another decision about a signal", await ScalarAsync($"SELECT 1 FROM cc_quota_observations WHERE observation_key='{signal}' AND source='{ClaudeQuotaSources.ClaudeConfigProfile}';") is null);
                case 31:
                    var old = _login[instance];
                    _login[instance] = (Any(_accounts), Any(_orgs));
                    Now += TimeSpan.FromMilliseconds(10);
                    await LinkAsync(instance, old, "close", Now.AddMilliseconds(-5));
                    if (Random.Next(3) != 0) await LinkAsync(instance, _login[instance], "open", Now.AddMilliseconds(-Random.Next(0, 6)));
                    return ("another login", _back == TimeSpan.Zero);
                case 32:
                    await LinkAsync(instance, Login(instance), Any(["open", "close"]), Moment());
                    return ("a login found later", false);
                case 33:
                    // One from before the period can still be the present one.
                    var before = Random.Next(3) == 0;
                    await PlanAsync(instance, before ? Now.AddHours(-Random.Next(26, 60)) : Moment(), Any(["team", "pro"]));
                    return ("a plan", !before);
                case < 36:
                    await SideAsync();
                    return ("a side call", true);
                case 36:
                    await RunAsync("INSERT INTO cc_meta(key,value) VALUES('setting.desktop_account_labels',$json) ON CONFLICT(key) DO UPDATE SET value=excluded.value;", ("$json", Random.Next(5) == 0 ? "{"
                        : JsonSerializer.Serialize(_accounts.ToDictionary(key => key, _ => Any(["school", "personal", "\u4e2a\u4eba", "x"])))));
                    return ("names for the accounts", true);
                case 37:
                    await RunAsync(Any([
                        "INSERT OR IGNORE INTO cc_instance_roots(root_path,instance_ids,first_seen_at,last_seen_at) VALUES('C:\\elsewhere','one',$stamp,$stamp);",
                        "UPDATE cc_instance_roots SET instance_ids=$name WHERE root_path=(SELECT root_path FROM cc_instance_roots ORDER BY random() LIMIT 1);",
                        "UPDATE cc_instance_roots SET first_seen_at=$stamp WHERE root_path=(SELECT root_path FROM cc_instance_roots ORDER BY random() LIMIT 1);"]),
                        ("$stamp", Stamp), ("$name", Any(["one", "two", "one,two"])));
                    return ("a directory", false);
                case < 40:
                    if (Random.Next(6) == 0) _bindings = null;
                    else await BindAsync(collision: Random.Next(4) == 0);
                    return ("the logins as they are now", false);
                case 40:
                    if (_bindings is { } same) _bindings = new(same.Identities, [.. same.Logins], same.Profiles);
                    return ("the same logins", true);
                case < 43:
                    if (_ahead) return ("nothing", true);
                    _ahead = true;
                    var (what, followable) = await ChangeAsync();
                    _ahead = false;
                    return (what + " by a clock that is ahead", followable);
                case < 47:
                    var statement = Any(Elsewhere);
                    await RunAsync(statement, ("$n", ++_number), ("$at", Time(Moment())), ("$stamp", Stamp), ("$account", Any(_accounts)[..16]), ("$org", Any(_orgs)[..16]));
                    return (statement, false);
                case 47:
                    Now += TimeSpan.FromMinutes(Random.Next(1, 30 * 60));
                    return ("hours without anything", true);
                case 48:
                    _back += TimeSpan.FromMinutes(Random.Next(1, 3 * 60));
                    Now -= _back;
                    return ("a clock that is set back", false);
                default:
                    return ("nothing", true);
            }
        }

        private static string[] Foreign()
        {
            // The last row of a table replaced in its place, or one in between: SQLite does not tell of the row that goes.
            static string Put(string table, string place, string columns, string changed) => $"INSERT OR REPLACE INTO {table}(rowid,{columns}) SELECT rowid,{changed} FROM {table} ORDER BY {place} LIMIT 1;";
            var result = new List<string>
            {
                "DELETE FROM cc_message_sources WHERE rowid=(SELECT rowid FROM cc_message_sources ORDER BY random() LIMIT 1);",
                "UPDATE OR REPLACE cc_message_sources SET message_key=(SELECT message_key FROM cc_messages ORDER BY random() LIMIT 1) WHERE rowid=(SELECT rowid FROM cc_message_sources ORDER BY random() LIMIT 1);",
                "DELETE FROM cc_message_observations WHERE rowid=(SELECT rowid FROM cc_message_observations ORDER BY random() LIMIT 1);",
                "UPDATE cc_message_observations SET accepted=1-IFNULL(accepted,1) WHERE rowid=(SELECT rowid FROM cc_message_observations ORDER BY random() LIMIT 1);",
                "UPDATE cc_message_observations SET first_seen_at=$stamp WHERE rowid=(SELECT rowid FROM cc_message_observations ORDER BY random() LIMIT 1);",
                "DELETE FROM cc_side_calls WHERE rowid=(SELECT rowid FROM cc_side_calls ORDER BY random() LIMIT 1);",
                "UPDATE cc_side_calls SET plugin='other', observed_at=$at WHERE rowid=(SELECT rowid FROM cc_side_calls ORDER BY random() LIMIT 1);",
                "DELETE FROM cc_owner_segments WHERE rowid=(SELECT rowid FROM cc_owner_segments ORDER BY random() LIMIT 1);",
                "UPDATE cc_owner_segments SET owner_account=$account WHERE rowid=(SELECT rowid FROM cc_owner_segments ORDER BY random() LIMIT 1);",
                "UPDATE cc_owner_segments SET owner_organization=$org WHERE rowid=(SELECT rowid FROM cc_owner_segments ORDER BY random() LIMIT 1);",
                "UPDATE cc_owner_segments SET root_path='C:\\roots\\two' WHERE rowid=(SELECT rowid FROM cc_owner_segments ORDER BY random() LIMIT 1);",
                "UPDATE cc_owner_segments SET starts_at=$at WHERE rowid=(SELECT rowid FROM cc_owner_segments WHERE starts_at IS NOT NULL ORDER BY random() LIMIT 1);",
                "UPDATE cc_owner_segments SET starts_at=NULL WHERE rowid=(SELECT rowid FROM cc_owner_segments ORDER BY random() LIMIT 1);",
                "UPDATE cc_owner_segments SET recorded_at=$stamp WHERE rowid=(SELECT rowid FROM cc_owner_segments ORDER BY random() LIMIT 1);",
                "UPDATE cc_messages SET observed_at=$at WHERE rowid=(SELECT rowid FROM cc_messages ORDER BY random() LIMIT 1);",
                "UPDATE cc_messages SET speed=IIF(speed='fast','standard','fast') WHERE rowid=(SELECT rowid FROM cc_messages ORDER BY random() LIMIT 1);",
                "DELETE FROM cc_messages WHERE rowid=(SELECT rowid FROM cc_messages ORDER BY random() LIMIT 1);",
                "UPDATE cc_attribution_decisions SET account=$account WHERE rowid=(SELECT rowid FROM cc_attribution_decisions ORDER BY random() LIMIT 1);",
                "UPDATE cc_quota_observations SET plan_type='changed' WHERE rowid=(SELECT rowid FROM cc_quota_observations ORDER BY random() LIMIT 1);",
                "UPDATE cc_quota_readings SET used_percent=98 WHERE rowid=(SELECT rowid FROM cc_quota_readings ORDER BY random() LIMIT 1);",
                "UPDATE claude_signal_decisions SET reason='changed' WHERE rowid=(SELECT rowid FROM claude_signal_decisions ORDER BY random() LIMIT 1);",
                "UPDATE claude_instance_account_links SET at=$at WHERE rowid=(SELECT rowid FROM claude_instance_account_links ORDER BY random() LIMIT 1);"
            };
            foreach (var table in new[] { "cc_attribution_decisions", "cc_quota_observations", "cc_quota_readings", "claude_signal_decisions", "claude_instance_account_links" })
                result.Add($"DELETE FROM {table} WHERE rowid=(SELECT rowid FROM {table} ORDER BY random() LIMIT 1);");
            foreach (var place in new[] { "rowid DESC", "random()" })
            {
                result.Add(Put("cc_messages", place, "message_key,session_id,observed_at,model,input_tokens,output_tokens,cache_write_5m_tokens,cache_write_1h_tokens,cache_read_tokens,is_sidechain,source_path",
                    "message_key,session_id,$at,model,input_tokens,output_tokens+1,cache_write_5m_tokens,cache_write_1h_tokens,cache_read_tokens,is_sidechain,source_path"));
                result.Add(Put("cc_message_sources", place, "message_key,source_path,session_id,observed_at,origin,first_seen_at", "message_key,source_path,session_id,observed_at,origin,first_seen_at"));
                result.Add(Put("cc_message_observations", place, "message_key,source_path,input_tokens,output_tokens,cache_write_5m_tokens,cache_write_1h_tokens,cache_read_tokens,web_search_requests,origin,first_seen_at,accepted",
                    "message_key,source_path,input_tokens,output_tokens+1,cache_write_5m_tokens,cache_write_1h_tokens,cache_read_tokens,web_search_requests,origin,first_seen_at,1"));
                result.Add(Put("cc_owner_segments", place, "path,seq,root_path,session_id,owner_account,owner_organization,starts_at,recorded_at",
                    "path,seq,root_path,session_id,owner_account,owner_organization,$at,recorded_at"));
                result.Add(Put("cc_owner_segments", place, "path,seq,root_path,session_id,owner_account,owner_organization,starts_at,recorded_at",
                    "path,seq,root_path,session_id,owner_account,$org,starts_at,recorded_at"));
                result.Add(Put("cc_attribution_decisions", place, "message_key,account,evidence,rules,decided_at", "message_key,$account,evidence,rules,decided_at"));
                result.Add(Put("cc_side_calls", place, "call_key,root_kind,session_key,observed_at,plugin,source,model,recorded_at", "call_key,root_kind,session_key,observed_at,plugin,'replaced','claude-fable-5-2',recorded_at"));
                result.Add(Put("claude_signal_decisions", place, "event_key,account_key,org_key,basis,reason,series_check,rule_version,recorded_at", "event_key,NULL,NULL,basis,'replaced',series_check,rule_version,recorded_at"));
                result.Add(Put("claude_instance_account_links", place, "instance,account_key,org_key,action,at,evidence,rule_version,recorded_at", "instance,account_key,org_key,action,$at,evidence,rule_version,recorded_at"));
                result.Add(Put("cc_quota_readings", place, "reading_key,observation_key,source,observed_at,window_key,limit_scope,used_percent,value_scale,resets_at", "reading_key,observation_key,source,observed_at,window_key,limit_scope,99,value_scale,resets_at"));
                result.Add(Put("cc_quota_observations", place, "observation_key,source,observed_at,observed_at_raw,ingested_at,instance,account_basis,plan_type,rate_limit_tier,content_hash",
                    "observation_key,source,observed_at,observed_at_raw,ingested_at,instance,account_basis,'replaced',rate_limit_tier,content_hash"));
            }
            return [.. result];
        }
    }
}
