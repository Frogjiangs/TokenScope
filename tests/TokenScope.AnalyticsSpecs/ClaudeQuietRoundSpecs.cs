using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Win32.SafeHandles;
using TokenScope.Core.ClaudeCode;

/// <summary>
/// A full round of the Claude collector does not list a folder again that has not changed. Whatever happens to the
/// transcripts, the round after it has to store the same as a collector that remembers nothing.
/// </summary>
internal static class ClaudeQuietRoundSpecs
{
    private static readonly DateTimeOffset At = new(2026, 12, 10, 8, 0, 0, TimeSpan.Zero);

    // ---- what a round finds ----

    public static Task EveryChangeIsFoundAsync() => WithWorldAsync(async world =>
    {
        var project = Path.Combine(world.Roots[0], "proj");
        var first = world.Write(Path.Combine(project, "s-first.jsonl"), "s-first", "msg_1", "msg_2");
        world.Write(Path.Combine(project, "s-first", "subagents", "agent-a.jsonl"), "s-first", "msg_a");
        world.Write(Path.Combine(world.Roots[1], "other", "s-second.jsonl"), "s-second", "msg_b");
        await world.RoundAsync("the first round", 4);
        await world.SettleAsync();

        async Task Case(string name, long expected, Action change, int listed = 1)
        {
            var before = world.Kept.FoldersListed;
            change();
            await world.RoundAsync(name, expected);
            if (OperatingSystem.IsWindows())
                Expect(world.Kept.FoldersListed - before == listed + world.Empty, $"{name}: {world.Kept.FoldersListed - before} folders were listed, not {listed} and {world.Empty} empty ones.");
            await world.SettleAsync();
        }

        await Case("nothing", 0, () => { }, 0);
        await Case("a line more", 1, () => File.AppendAllText(first, Message("s-first", "msg_3") + "\n"), 0);
        using (var writer = new FileStream(first, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0))
            await Case("a line more by a writer that never closes", 1, () => writer.Write(Encoding.UTF8.GetBytes(Message("s-first", "msg_4") + "\n")), 0);
        await Case("other content of the same size", 0, () => Overwrite(first, File.ReadAllText(first).Replace("msg_4", "msg_9")), 0);
        await Case("cut to one line", 1, () => File.WriteAllText(first, Message("s-first", "msg_1") + "\n"), 0);
        void Replace(params string[] messages) =>
            File.Move(world.Write(Path.Combine(world.Directory, "aside", "next.jsonl"), "s-first", messages), first, overwrite: true);
        // A longer file goes on where the one before it ended, as it always has.
        await Case("a longer file in its place", 2, () => Replace("msg_5", "msg_6", "msg_7"));
        await Case("a shorter file in its place", 1, () => Replace("msg_8"));
        await Case("a file of the same size in its place", 0, () => Replace("msg_0"));
        await Case("a new transcript", 1, () => world.Write(Path.Combine(project, "s-new.jsonl"), "s-new", "msg_c"));
        await Case("a new session folder, five levels down", 1, () =>
            world.Write(Path.Combine(project, "s-new", "subagents", "workflows", "wf_1", "agent-b.jsonl"), "s-new", "msg_d"), 5);
        await Case("a new transcript whose folder gets its old time back", 1, () =>
        {
            var time = Directory.GetLastWriteTimeUtc(project);
            world.Write(Path.Combine(project, "s-quiet.jsonl"), "s-quiet", "msg_g");
            Directory.SetLastWriteTimeUtc(project, time);
        });
        await Case("another name", 1, () => File.Move(Path.Combine(project, "s-new.jsonl"), Path.Combine(project, "s-renamed.jsonl")));
        await Case("the same name in capitals", 0, () => File.Move(Path.Combine(project, "s-renamed.jsonl"), Path.Combine(project, "S-RENAMED.jsonl")));
        await Case("archived with its folder", 1, () => Directory.Move(Path.Combine(project, "s-new"), Path.Combine(world.Roots[0], "archive")), 6);
        await Case("moved to the other configuration", 1, () =>
            File.Move(Path.Combine(project, "S-RENAMED.jsonl"), Path.Combine(world.Roots[1], "other", "s-renamed.jsonl")), 2);
        await Case("a whole project folder is gone", 0, () => Directory.Delete(Path.Combine(world.Roots[0], "archive"), recursive: true));
        await Case("back again under its old name", 1, () =>
            world.Write(Path.Combine(world.Roots[0], "archive", "subagents", "workflows", "wf_1", "agent-b.jsonl"), "s-new", "msg_d", "msg_e"), 5);

        var calls = Path.Combine(project, "s-first", "subagents", "model-calls", "calls.jsonl.record");
        await Case("the record of a side call", 0, () => { Directory.CreateDirectory(Path.GetDirectoryName(calls)!); File.WriteAllText(calls, Side("s-first", 1) + "\n"); }, 2);
        await Case("another side call in it", 0, () => File.AppendAllText(calls, Side("s-first", 2) + "\n"), 0);
        Expect(await world.CountAsync("cc_side_calls") == 2, "The side calls were not stored.");

        world.Write(Path.Combine(project, "s-late.jsonl"), "s-late", "msg_f");
        world.Restart();
        await world.RoundAsync("written while the service was down", 1);
    });

    public static async Task RandomChangesAsync()
    {
        foreach (var seed in new[] { 58, 581 })
            await WithWorldAsync(async world =>
            {
                var random = new Random(seed);
                var number = 0;
                long folders = 0, listed = 0;
                string Id() => $"msg_{++number:00000}";
                string Folder()
                {
                    var known = world.Roots.SelectMany(root => Directory.GetDirectories(root, "*", SearchOption.AllDirectories)).ToArray();
                    if (known.Length > 0 && random.Next(3) != 0) return known[random.Next(known.Length)];
                    var path = Path.Combine(world.Roots[random.Next(2)], $"p{random.Next(4)}");
                    return random.Next(2) == 0 ? path : Path.Combine(path, $"s-{random.Next(5)}", "subagents");
                }
                await world.RoundAsync("nothing yet", 0);
                for (var step = 0; step < 45; step++)
                {
                    await world.SettleAsync();
                    var all = world.Roots.SelectMany(root => Directory.GetFiles(root, "*.jsonl", SearchOption.AllDirectories)).Order(StringComparer.Ordinal).ToArray();
                    for (var changes = random.Next(4); changes > 0; changes--)
                    {
                        var path = all.Length == 0 ? null : all[random.Next(all.Length)];
                        if (path is null || !File.Exists(path)) path = null;
                        var name = $"s-{random.Next(6)}";
                        switch (path is null ? 0 : random.Next(11))
                        {
                            case 0 or 1:
                                var fresh = Path.Combine(Folder(), $"{name}.jsonl");
                                if (!File.Exists(fresh)) world.Write(fresh, name, Id(), Id());
                                break;
                            case 2 or 3:
                                File.AppendAllText(path!, Message(name, Id()) + "\n");
                                break;
                            case 4:
                                var times = File.GetLastWriteTimeUtc(path!);
                                Overwrite(path!, File.ReadAllText(path!).Replace("\"msg_0", "\"msg_9"));
                                if (random.Next(2) == 0) File.SetLastWriteTimeUtc(path!, times);
                                break;
                            case 5:
                                File.WriteAllLines(path!, File.ReadLines(path!).Take(1).ToArray());
                                break;
                            case 6:
                                var next = world.Write(Path.Combine(world.Directory, "aside", "next.jsonl"), name, Id());
                                File.Move(next, path!, overwrite: true);
                                break;
                            case 7:
                                var target = Path.Combine(Folder(), Path.GetFileName(path!));
                                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                                if (!File.Exists(target)) File.Move(path!, target);
                                break;
                            case 8:
                                var from = Path.GetDirectoryName(path!)!;
                                var to = Path.Combine(world.Roots[random.Next(2)], $"moved-{step}-{changes}");
                                if (!world.Roots.Contains(from)) Directory.Move(from, to);
                                break;
                            case 9:
                                File.Delete(path!);
                                break;
                            case 10:
                                if (random.Next(3) == 0 && !world.Roots.Contains(Path.GetDirectoryName(path!)!)) Directory.Delete(Path.GetDirectoryName(path!)!, recursive: true);
                                break;
                        }
                    }
                    var before = world.Kept.FoldersListed;
                    await world.RoundAsync($"seed {seed}, step {step}", null);
                    listed += world.Kept.FoldersListed - before - world.Empty;
                    folders += world.Roots.Sum(root => 1 + Directory.GetDirectories(root, "*", SearchOption.AllDirectories).Length);
                }
                Expect(!OperatingSystem.IsWindows() || listed < folders / 2, $"Seed {seed}: {listed} of {folders} folders were listed again.");
            });
    }

    // ---- what the times of a folder do not say ----

    public static Task TimesThatSayNothingAsync() => WithWorldAsync(async world =>
    {
        if (!OperatingSystem.IsWindows()) return;
        var project = Path.Combine(world.Roots[0], "proj");
        world.Write(Path.Combine(project, "s-1.jsonl"), "s-1", "msg_1");
        await world.RoundAsync("the first round", 1);

        // Two changes within one step of the clock carry the same time.
        var stamp = Times.Of(project);
        world.Write(Path.Combine(project, "s-2.jsonl"), "s-2", "msg_2");
        Times.Set(project, stamp);
        await world.RoundAsync("a second change at the time of the first", 1);

        // Whoever can set the change time can hide a new file for ten minutes, not longer, and not from a rescan.
        await world.SettleAsync();
        stamp = Times.Of(project);
        world.Write(Path.Combine(project, "s-3.jsonl"), "s-3", "msg_3");
        Times.Set(project, stamp);
        world.Clock += (long)ClaudeFolderListings.Longest.TotalMilliseconds;
        await world.RoundAsync("a forged change time, ten minutes later", 1);
        await world.SettleAsync();
        stamp = Times.Of(project);
        world.Write(Path.Combine(project, "s-4.jsonl"), "s-4", "msg_4");
        Times.Set(project, stamp);
        Expect((await world.Kept.RescanAllAsync()).NewMessages == 1, "Reading everything again relied on a kept listing.");
        await world.RoundAsync("the same for the collector it is compared with", null, compareRecords: false);

        // An empty folder turns into a link in its place. Its own folder says nothing about that, and links are not followed.
        var link = Directory.CreateDirectory(Path.Combine(project, "s-1")).FullName;
        await world.RoundAsync("an empty folder", 0);
        await world.SettleAsync();
        var elsewhere = world.Write(Path.Combine(world.Directory, "aside", "s-5.jsonl"), "s-5", "msg_5");
        Times.Link(link, Path.GetDirectoryName(elsewhere)!);
        try
        {
            await world.RoundAsync("a folder that became a link", 0);
        }
        finally
        {
            Directory.Delete(link);
        }

        // Access denied and an empty folder look the same.
        await world.SettleAsync();
        stamp = Times.Of(project);
        var folder = new DirectoryInfo(project);
        var rule = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ListDirectory, AccessControlType.Deny);
        var access = folder.GetAccessControl();
        access.AddAccessRule(rule);
        folder.SetAccessControl(access);
        try
        {
            File.AppendAllText(Path.Combine(project, "s-1.jsonl"), Message("s-1", "msg_6") + "\n");
            Times.Set(project, stamp with { Changed = stamp.Changed + 1 });
            await world.RoundAsync("a folder that cannot be listed", 0);
        }
        finally
        {
            access.RemoveAccessRule(rule);
            folder.SetAccessControl(access);
        }
        Times.Set(project, stamp with { Changed = stamp.Changed + 1 });
        await world.RoundAsync("a folder that can be listed again", 1);
    });

    // ---- quota readings ----

    public static async Task KeptReadingsAsync()
    {
        foreach (var seed in new[] { 5, 58 })
        {
            var root = Directory.CreateTempSubdirectory("ts-claude-kept-").FullName;
            try
            {
                var random = new Random(seed);
                var database = Path.Combine(root, "claude-code.db");
                var ledger = new ClaudeCodeStore(database);
                await ledger.InitializeAsync();
                var kept = new ClaudeQuotaSignalStore(database);
                await kept.InitializeAsync();
                var full = new ClaudeQuotaSignalStore(database) { KeepSignals = false };
                var (mine, theirs, parser) = (new ClaudeQuotaIdentities(), new ClaudeQuotaIdentities(), new ClaudeQuotaIdentities());
                var links = new List<ClaudeQuotaLink>();
                var number = 0;
                var rebuilt = 1;

                async Task Same(string what)
                {
                    foreach (var identities in new[] { mine, theirs })
                        foreach (var id in new[] { ClaudeQuotaWorld.A, ClaudeQuotaWorld.B })
                        {
                            identities.Account(id.Id);
                            identities.Organization(id.Org);
                        }
                    for (var n = 0; n <= number; n++) foreach (var identities in new[] { mine, theirs }) { identities.Event($"event-{n}"); identities.Session($"session-{n % 7}"); }
                    var now = At.AddDays(20);
                    var changed = await kept.ResolveAsync(mine, [.. links], [], [], now, default);
                    var expected = await full.ResolveAsync(theirs, [.. links], [], [], now, default);
                    Expect(changed == expected || links.Count > 0, $"seed {seed}, {what}: whether something changed differs.");
                    Expect(Text(kept) == Text(full), $"seed {seed}, {what}: the verdicts differ from those of a full read.");
                    Expect(kept.SignalBookCounts.Built == rebuilt, $"seed {seed}, {what}: read in full {kept.SignalBookCounts.Built} times, not {rebuilt}.");
                }

                async Task Add(int count)
                {
                    var records = new List<ClaudeQuotaRecord>();
                    for (; count > 0; count--)
                    {
                        // In any order, some at the same moment as another one.
                        var at = At.AddMinutes(random.Next(200) * 5);
                        var login = random.Next(2) == 0 ? ClaudeQuotaWorld.A : ClaudeQuotaWorld.B;
                        if (random.Next(5) == 0)
                        {
                            records.Add(ClaudeQuotaSignalRecords.FromConfigSnapshot(ClaudeQuotaSignalParsers.ParseClaudeConfig(Encoding.UTF8.GetBytes(
                                Config(login, at, random.Next(60))), parser)!, "t3:" + login.Instance, null, at)!);
                            links.Add(new(login.Instance, login.Key, ClaudeQuotaSignalKeys.Hash(login.Org)!, at, "claude_json_snapshot"));
                        }
                        else records.Add(ClaudeQuotaSignalRecords.FromRateLimitEvent(ClaudeQuotaSignalParsers.ParseT3LogLine(
                            Event(login.Instance, at, ++number, random.Next(60)), parser)!, ClaudeQuotaSources.T3ProviderLog, "events.log", at));
                    }
                    await kept.InsertAsync(records);
                }

                await Add(20);
                await Same("the first pass");
                for (var step = 0; step < 12; step++)
                {
                    switch (random.Next(4))
                    {
                        case 0: break;
                        case 1:
                            await ledger.SaveSideCallsAsync([new($"call-{step}", random.Next(2) == 0 ? "t3:one" : "dotclaude", ClaudeQuotaSignalKeys.Hash($"session-{step % 7}")!,
                                At.AddMinutes(step), "plugin", null, "claude-haiku-5-5")], default);
                            break;
                        default: await Add(random.Next(1, 5)); break;
                    }
                    await Same($"step {step}");
                }
                Expect(kept.SignalBookCounts is { Followed: 12, Rows: < 80 }, $"seed {seed}: {kept.SignalBookCounts} for twelve passes.");

                // Another program changes a stored row: with the trigger in place the epoch says so, without it the schema version.
                await ExecuteAsync(database, "UPDATE cc_side_calls SET observed_at = '2026-12-11T00:00:00.000Z';");
                rebuilt += (await ScalarAsync(database, "SELECT COUNT(*) FROM cc_side_calls;")) == 0 ? 0 : 1;
                await Same("a changed side call");
                var trigger = "CREATE TRIGGER cc_quota_readings_append_only_update BEFORE UPDATE ON cc_quota_readings BEGIN SELECT RAISE(ABORT, 'cc_quota_readings is append-only'); END;";
                await ExecuteAsync(database, "DROP TRIGGER cc_quota_readings_append_only_update; UPDATE cc_quota_readings SET used_percent = 77 WHERE rowid % 2 = 0; " + trigger);
                rebuilt++;
                await Same("a changed reading");

                // A reading that was stored before its observation is not in any tail.
                var copy = Path.Combine(root, "earlier.db");
                await ExecuteAsync(database, $"VACUUM INTO '{copy}';");
                const string row = "'late-reading', 'late', 't3_provider_log', '2026-12-12T00:00:00.000Z', 'five_hour', 'five_hour', 12, 'ratio'";
                await ExecuteAsync(database, $"INSERT INTO cc_quota_readings (reading_key, observation_key, source, observed_at, window_key, limit_scope, used_percent, value_scale) VALUES ({row});");
                rebuilt++;
                await Same("a reading without its observation");
                await ExecuteAsync(database, "INSERT INTO cc_quota_observations (observation_key, source, observed_at, observed_at_raw, ingested_at, account_basis, content_hash, instance) "
                    + "VALUES ('late', 't3_provider_log', '2026-12-12T00:00:00.000Z', '', '2026-12-12T00:00:00.000Z', 'none', '', 'one');");
                rebuilt++;
                await Same("the observation after its reading");

                // An earlier copy of the database takes its place.
                SqliteConnection.ClearAllPools();
                foreach (var file in Directory.GetFiles(root, "claude-code.db-*")) File.Delete(file);
                File.Copy(copy, database, overwrite: true);
                rebuilt++;
                await Same("an earlier copy of the database");
                await Add(2);
                await Same("after that");

                // Without the guards nothing is kept.
                await ExecuteAsync(database, "DROP TRIGGER cc_page_quota_cc_quota_readings_delete;");
                rebuilt++;
                await Same("a guard is gone");
                rebuilt++;
                await Same("it is still gone");
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private static string Text(ClaudeQuotaSignalStore store) => JsonSerializer.Serialize(new
    {
        Verdicts = store.Resolutions.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => x.Key + " " + x.Value),
        Pools = store.CapturePools() is var pools ? pools.Accounts.Select(x => new { x.Observations, x.MultipleOrganizations, Pools = x.Pools.Select(p => p.ToString()) }) : null,
        Logins = store.CapturePools().Bindings?.Logins.Select(x => x.ToString()),
        store.CapturePools().Quarantined, store.CapturePools().Unlinked
    });

    // ---- numbers of the directories ----

    public static async Task DirectoryNumbersAsync()
    {
        var root = Directory.CreateTempSubdirectory("ts-claude-numbers-").FullName;
        try
        {
            var random = new Random(58);
            var database = Path.Combine(root, "claude-code.db");
            var store = new ClaudeCodeStore(database);
            await store.InitializeAsync();
            using var passes = new ClaudeScanPasses(database, null);
            string[] roots = [@"C:\made-up\one", @"C:\made-up\two", @"C:\made-up\three"];
            foreach (var name in roots)
                await ExecuteAsync(database, $"INSERT INTO cc_instance_roots (root_path, first_seen_at, last_seen_at, identity_principals) VALUES ('{name}', '', '', 0);");
            var row = 0;
            Task Source(int message, string? directory) => ExecuteAsync(database, $"""
                INSERT INTO cc_message_sources (message_key, source_path, root_path, observed_at, origin, first_seen_at)
                VALUES ('m{message}', 'file{++row}', {(directory is null ? "NULL" : $"'{directory}'")}, '', 'scan', '');
                """);
            var kept = 0;
            for (var step = 0; step < 400; step++)
            {
                var name = roots[random.Next(3)];
                // Mostly every source has its directory: nothing is kept as long as one has not.
                switch (random.Next(12))
                {
                    case 0 when random.Next(4) == 0: await Source(random.Next(200), null); break;
                    case 0 or 1: await ExecuteAsync(database, $"UPDATE cc_message_sources SET root_path = '{name}' WHERE root_path IS NULL;"); break;
                    case 2: await ExecuteAsync(database, "DELETE FROM cc_message_sources WHERE rowid = (SELECT MIN(rowid) FROM cc_message_sources);"); break;
                    case 3: await ExecuteAsync(database, "DELETE FROM cc_message_sources WHERE rowid = (SELECT MAX(rowid) FROM cc_message_sources);"); break;
                    case 4: await Source(1000 + step, name); break;
                    case 5:
                        await ExecuteAsync(database, $"""
                            INSERT INTO cc_owner_segments (path, seq, root_path, session_id, owner_account, starts_at, recorded_at)
                            VALUES ('file{step}', 1, '{name}', 's', 'owner{random.Next(5) / 4}', {(random.Next(3) == 0 ? "NULL" : $"'2026-12-{random.Next(1, 28):00}'")}, '');
                            """);
                        break;
                    case 6: await ExecuteAsync(database, $"UPDATE cc_instance_roots SET first_start_at = {(random.Next(2) == 0 ? "NULL" : "'2026-11-30'")}, identity_account = {(random.Next(2) == 0 ? "NULL" : "'owner0'")} WHERE root_path = '{name}';"); break;
                    case 7 when random.Next(3) == 0: await ExecuteAsync(database, $"DELETE FROM cc_owner_segments WHERE root_path = '{name}';"); break;
                    default: await Source(random.Next(200), name); break;
                }

                var before = passes.Shared?.ByRoot;
                var (stats, _) = await ClaudeCodeStore.ReadRootsPassAsync(passes, default);
                if (passes.Shared!.Mark is not null && ReferenceEquals(passes.Shared.ByRoot, before)) kept++;
                var expected = await store.GetRootStatsAsync(default);
                Expect(stats.OrderBy(x => x.RootPath).SequenceEqual(expected.OrderBy(x => x.RootPath)), $"Step {step}: the numbers of the directories differ from a count of everything.");
                // The mapping by its definition: every owner of the directory counted.
                await store.RefreshAttributionAsync(new(true), 100, default);
                Expect(await ScalarAsync(database, """
                    SELECT COUNT(*) FROM (SELECT roots.*,
                        (SELECT COUNT(DISTINCT owner_account) FROM cc_owner_segments AS s WHERE s.root_path = roots.root_path) AS owners,
                        (SELECT MIN(owner_account) FROM cc_owner_segments AS s WHERE s.root_path = roots.root_path) AS owner,
                        COALESCE(first_start_at, (SELECT MIN(starts_at) FROM cc_owner_segments AS s WHERE s.root_path = roots.root_path)) AS since
                        FROM cc_instance_roots AS roots)
                    WHERE (mapping_state, mapped_account, mapped_since) IS NOT (CASE
                        WHEN owners > 1 OR identity_account <> owner THEN 'multiple-principals'
                        WHEN owners = 0 AND identity_account IS NULL THEN 'no-identity'
                        WHEN since IS NULL THEN 'no-start-time' ELSE 'sole-principal' END,
                        CASE WHEN owners > 1 OR identity_account <> owner OR since IS NULL THEN NULL ELSE COALESCE(identity_account, owner) END,
                        CASE WHEN owners > 1 OR identity_account <> owner OR owners = 0 AND identity_account IS NULL THEN NULL ELSE since END);
                    """) == 0, $"Step {step}: a directory was given another account than its owners say.");
            }
            Expect(kept is > 60 and < 340, $"The kept numbers were used {kept} times in 400 steps.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    // ---- helpers ----

    /// <summary>Two configurations, a collector that keeps listings, and one that is new in every round.</summary>
    private sealed class World(string directory)
    {
        public string Directory => directory;
        public string[] Roots { get; } = [Path.Combine(directory, "one", "projects"), Path.Combine(directory, "two", "projects")];
        public long Clock { get; set; } = 1_000_000;
        public ClaudeCodeCollector Kept { get; private set; } = null!;
        private string Mine => Path.Combine(directory, "kept.db");
        private string Theirs => Path.Combine(directory, "new.db");
        private int _settled;

        public async Task BeginAsync()
        {
            foreach (var root in Roots) System.IO.Directory.CreateDirectory(root);
            await new ClaudeCodeStore(Mine).InitializeAsync();
            await new ClaudeCodeStore(Theirs).InitializeAsync();
            Restart();
        }

        public void Restart() => Kept = New(Mine);

        private ClaudeCodeCollector New(string database) => new(new ClaudeCodeStore(database), Roots) { ColdFileTiering = true, MonotonicMilliseconds = () => Clock };

        public string Write(string path, string session, params string[] messages)
        {
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, string.Concat(messages.Select(id => Message(session, id) + "\n")));
            return path;
        }

        /// <summary>All folders look as if nothing had happened to them for an hour, and a round has seen them so.</summary>
        public async Task SettleAsync()
        {
            if (!OperatingSystem.IsWindows()) return;
            _settled++;
            var then = DateTime.UtcNow.AddHours(-1).ToFileTimeUtc() + _settled;
            foreach (var folder in Roots.Concat(Roots.SelectMany(root => System.IO.Directory.GetDirectories(root, "*", SearchOption.AllDirectories))))
                Times.Set(folder, Times.Of(folder) with { Written = then, Changed = then });
            await RoundAsync("a quiet round", 0);
            var before = Kept.FoldersListed;
            await RoundAsync("another quiet round", 0);
            Expect(Kept.FoldersListed - before == Empty, $"{Kept.FoldersListed - before} folders were listed again although nothing had changed.");
        }

        public async Task RoundAsync(string what, long? records, bool compareRecords = true)
        {
            // A full round without waiting for one: listings are also given up after some time.
            Kept.SimulateWatcherEvent(error: true);
            var mine = await Kept.ScanLoopStepAsync();
            await using var fresh = New(Theirs);
            var theirs = await fresh.ScanLoopStepAsync();
            Expect(mine.FullPass && theirs.FullPass, $"{what}: not a full round.");
            Expect(mine.Files == theirs.Files, $"{what}: {mine.Files} files were found, not {theirs.Files}.");
            Expect(!compareRecords || mine.Records == theirs.Records, $"{what}: {mine.Records} records were read, not {theirs.Records}.");
            Expect(records is null || mine.Records == records, $"{what}: {mine.Records} records were read, not {records}.");
            var found = Kept.GetStatus().Roots.Zip(fresh.GetStatus().Roots);
            Expect(found.All(x => (x.First.State, x.First.FilesFound, x.First.DeepDirectoriesSkipped) == (x.Second.State, x.Second.FilesFound, x.Second.DeepDirectoriesSkipped)),
                $"{what}: the numbers of a directory differ.");
            foreach (var question in new[]
                     {
                         "SELECT message_key, session_id, observed_at, input_tokens, output_tokens, project_dir, source_path FROM cc_messages",
                         "SELECT message_key, source_path, root_path, session_id, is_subagent, parent_path FROM cc_message_sources",
                         "SELECT path, offset, size, last_write_at, root_path FROM cc_files", "SELECT call_key, session_key, observed_at FROM cc_side_calls",
                         "SELECT message_key, account, evidence FROM cc_message_attribution"
                     })
                Expect(await RowsAsync(Mine, question) == await RowsAsync(Theirs, question), $"{what}: the ledger differs ({question[..40]}).");
        }

        /// <summary>Folders with nothing in them. They are always listed again.</summary>
        public int Empty => Roots.Concat(Roots.SelectMany(root => System.IO.Directory.GetDirectories(root, "*", SearchOption.AllDirectories)))
            .Count(static folder => !System.IO.Directory.EnumerateFileSystemEntries(folder).Any());

        public Task<long> CountAsync(string table) => ScalarAsync(Mine, $"SELECT COUNT(*) FROM {table};");

        private static async Task<string> RowsAsync(string database, string question)
        {
            await using var connection = new SqliteConnection($"Data Source={database}");
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = question;
            await using var reader = await command.ExecuteReaderAsync();
            var rows = new List<string>();
            while (await reader.ReadAsync())
                rows.Add(string.Join('|', Enumerable.Range(0, reader.FieldCount).Select(n => Convert.ToString(reader.GetValue(n), CultureInfo.InvariantCulture))));
            rows.Sort(StringComparer.Ordinal);
            return string.Join('\n', rows);
        }
    }

    private static async Task WithWorldAsync(Func<World, Task> run)
    {
        var directory = Directory.CreateTempSubdirectory("ts-claude-quiet-").FullName;
        try
        {
            var world = new World(directory);
            await world.BeginAsync();
            await run(world);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    private static void Overwrite(string path, string text)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        Expect(file.Length == Encoding.UTF8.GetByteCount(text), "The spec changed the size.");
        file.Write(Encoding.UTF8.GetBytes(text));
    }

    private static string Message(string session, string id) => JsonSerializer.Serialize(new
    {
        parentUuid = "parent", isSidechain = false,
        message = new { model = "claude-opus-5-5", id, type = "message", role = "assistant", content = new[] { new { type = "text", text = "ok" } },
            usage = new { input_tokens = 10, cache_creation_input_tokens = 0, cache_read_input_tokens = 0, output_tokens = 1 } },
        requestId = "req_" + id, type = "assistant", uuid = Guid.NewGuid().ToString(), timestamp = At.ToString("O"), sessionId = session, entrypoint = "t3-code"
    });

    private static string Side(string session, int second) => JsonSerializer.Serialize(new
    {
        type = "attachment", uuid = Guid.NewGuid().ToString(), timestamp = At.AddSeconds(second).ToString("O"), sessionId = session,
        attachment = new { type = "model_call", plugin = "plugin", source = "source", sent = new { model = "claude-haiku-5-5" } }
    });

    private static string Event(string instance, DateTimeOffset at, int number, int used)
    {
        var written = at.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
        var reset = At.AddHours(5 * (1 + Math.Floor((at - At).TotalHours / 5))).ToUnixTimeSeconds();
        return $"[{written}] NTIVE: {{\"provider\":\"claudeAgent\",\"protocol\":\"claude-agent-sdk.query\",\"kind\":\"protocol\","
            + $"\"providerSessionId\":\"provider-session:provider-instance:{instance}:thread:t%3Ax:session-{number % 7}\","
            + "\"event\":{\"direction\":\"incoming\",\"stage\":\"decoded\",\"payload\":{\"type\":\"rate_limit_event\","
            + $"\"rate_limit_info\":{{\"status\":\"allowed\",\"resetsAt\":{reset},\"rateLimitType\":\"five_hour\","
            + $"\"unifiedWindows\":{{\"five_hour\":{{\"utilization\":0.{used:00},\"resetsAt\":{reset},\"status\":\"allowed\"}}}}}},"
            + $"\"uuid\":\"event-{number}\",\"session_id\":\"session-{number % 7}\",\"written_at\":\"{written}\"}}}}}}";
    }

    private static string Config(ClaudeQuotaWorld.Login login, DateTimeOffset at, int used)
    {
        var ms = at.ToUnixTimeMilliseconds();
        return $"{{\"oauthAccount\":{{\"accountUuid\":\"{login.Id}\",\"organizationUuid\":\"{login.Org}\",\"organizationType\":\"claude_max\",\"profileFetchedAt\":{ms}}},"
            + $"\"cachedUsageUtilization\":{{\"fetchedAtMs\":{ms},\"accountUuid\":\"{login.Id}\",\"utilization\":{{\"five_hour\":{{\"utilization\":{used},\"resets_at\":\"{at.AddHours(2):O}\"}}}}}}}}";
    }

    private static async Task ExecuteAsync(string database, string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={database}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<long> ScalarAsync(string database, string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={database}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    /// <summary>The times of a folder with the change time, which only this way can be set.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private record struct Times(long Created, long Accessed, long Written, long Changed, uint Attributes)
    {
        public static Times Of(string folder)
        {
            using var handle = Open(folder);
            if (!GetFileInformationByHandleEx(handle, 0, out var times, 40)) throw new IOException($"Times not read: {Marshal.GetLastPInvokeError()}");
            return times;
        }

        public static void Set(string folder, Times times)
        {
            using var handle = Open(folder);
            if (!SetFileInformationByHandle(handle, 0, ref times, 40)) throw new IOException($"Times not set: {Marshal.GetLastPInvokeError()}");
        }

        /// <summary>Makes an empty folder a junction without touching the folder it is in.</summary>
        public static void Link(string folder, string target)
        {
            var name = Encoding.Unicode.GetBytes(@"\??\" + target + "\0" + target + "\0");
            var (first, second) = ((ushort)Encoding.Unicode.GetByteCount(@"\??\" + target), (ushort)Encoding.Unicode.GetByteCount(target));
            using var buffer = new MemoryStream();
            using var writer = new BinaryWriter(buffer);
            writer.Write(0xA0000003u); // mount point
            writer.Write((ushort)(8 + name.Length));
            foreach (var number in new ushort[] { 0, 0, first, (ushort)(first + 2), second }) writer.Write(number);
            writer.Write(name);
            using var handle = Open(folder);
            if (!DeviceIoControl(handle, 0x900A4, buffer.ToArray(), (uint)buffer.Length, IntPtr.Zero, 0, out _, IntPtr.Zero))
                throw new IOException($"Not linked: {Marshal.GetLastPInvokeError()}");
        }

        private static SafeFileHandle Open(string folder)
        {
            // Read and write attributes, sharing everything, a folder, the link itself.
            var handle = CreateFileW(folder, 0x180, 7, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
            return handle.IsInvalid ? throw new IOException($"Not opened: {Marshal.GetLastPInvokeError()}") : handle;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, out Times times, uint size);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetFileInformationByHandle(SafeFileHandle file, int kind, ref Times times, uint size);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DeviceIoControl(SafeFileHandle file, uint code, byte[] input, uint inputSize, IntPtr output, uint outputSize, out uint returned, IntPtr overlapped);
    }
}
