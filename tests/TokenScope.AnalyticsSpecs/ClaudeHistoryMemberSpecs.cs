using System.Reflection;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Analytics;
using TokenScope.Core.ClaudeCode;
using TokenScope.Core.Collectors;
using TokenScope.Core.Configuration;
using TokenScope.Core.Hosting;
using TokenScope.Core.Ingestion;
using TokenScope.Core.Monitoring;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;

internal static class ClaudeHistoryMemberSpecs
{
    public static async Task RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("claude-history-members-");
        try { await CheckAsync(root.FullName); }
        finally
        {
            SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }

    private static async Task CheckAsync(string root)
    {
        var paths = FixtureSources.Open(root);
        Directory.CreateDirectory(paths.CodexSessionsRoot);
        var repo = new TelemetryRepository(Path.Combine(root, "local.db"));
        await repo.InitializeAsync();
        await using var codex = new CodexCollector(new CodexCollectorOptions
            { SessionsRoot = paths.CodexSessionsRoot, CaptureMessageContent = false, EnableFileSystemWatcher = false },
            new TelemetryIngestor(new CodexEventParser(), repo), repo);
        await using var host = new LocalDashboardHost(repo, codex, new SettingsStore(Path.Combine(root, "local.json")),
            new CodexProcessMonitor(), root, sessionTitleIndex: new CodexSessionTitleIndex(repo, paths.CodexSessionIndex));
        host.AttachFixtureSources(paths);
        var tracker = host._snapshotRevisions;
        var otherHome = Path.Combine(root, "other-t3");
        var t3Homes = new[] { paths.T3Home, otherHome };
        var extra = new List<string>();
        var signals = new ClaudeQuotaSignalCollector(new ClaudeQuotaSignalStore(Path.Combine(root, "signals.db"), tracker),
            new ClaudeQuotaSignalOptions { T3Homes = t3Homes, ExtraConfigDirectories = extra });
        host.AttachClaudeQuotaSignals(signals);
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var held = typeof(LocalDashboardHost).GetMethod("OverviewAccountHeld", flags)!.CreateDelegate<OverviewAccountHeld>(host);
        var read = typeof(LocalDashboardHost).GetMethod("ReadClaudeOverviewQuotaAsync", flags)!.CreateDelegate<LocalDashboardHost.OverviewQuotaReader>(host);
        var book = new QuotaFigureBook(tracker, held);
        var at = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var settings = Path.Combine(Directory.CreateDirectory(Path.Combine(paths.T3Home, "userdata")).FullName, "settings.json");
        var campus = Directory.CreateDirectory(Path.Combine(root, "campus")).FullName;
        var home = Directory.CreateDirectory(Path.Combine(root, "home")).FullName;
        var login = Path.Combine(campus, ".claude.json");
        var homeLogin = Path.Combine(home, ".claude.json");
        var actor = Guid.NewGuid().ToString();
        var org = Guid.NewGuid().ToString();
        string Profile(string id, string organization, string plan, int minutesAgo = 8, int used = 30) => JsonSerializer.Serialize(new
        {
            oauthAccount = new { accountUuid = id, organizationUuid = organization, organizationType = plan,
                organizationRateLimitTier = "fixture_tier", profileFetchedAt = at.AddMinutes(-minutesAgo - 2).ToUnixTimeMilliseconds() },
            cachedUsageUtilization = new { accountUuid = id, fetchedAtMs = at.AddMinutes(-minutesAgo).ToUnixTimeMilliseconds(),
                utilization = new { limits = new[] { new { kind = "weekly_all", is_active = true, percent_precise = used, resets_at = at.AddDays(3) } } } }
        });
        async Task Scan(string? name, string? personal = null)
        {
            var providers = new Dictionary<string, object>();
            if (name != null) providers[name] = new { driver = "claudeAgent", config = new { homePath = campus } };
            if (personal != null) providers[personal] = new { driver = "claudeAgent", config = new { homePath = home } };
            File.WriteAllText(settings, JsonSerializer.Serialize(new { providerInstances = providers }));
            await signals.RunOnceAsync();
        }
        Task Label(string? slot) => signals.Store.SetMetaAsync("setting." + ClaudeCodeAnalyticsService.DesktopAccountLabelsKey,
            slot is null ? "{}" : JsonSerializer.Serialize(new Dictionary<string, string> { [ClaudeQuotaSignalKeys.Digest(actor)] = slot }));
        async Task<OverviewQuota> Refresh()
        {
            var fence = tracker.Capture();
            var quota = await read(at, 7, default);
            book.Take(fence, QuotaFigures.Read(quota, at), at, at);
            return quota;
        }
        JsonElement[] Members(OverviewSnapshot? packet = null) => JsonSerializer.SerializeToElement(book.HistoryMembers(packet?.Data.Quota))
            .GetProperty("anthropic").EnumerateArray().ToArray();
        static string? Ref(JsonElement row) => row.GetProperty("historyRef").GetString();
        var failures = new List<string>();
        void Expect(bool ok, string what) { if (!ok) failures.Add(what); }
        OverviewSnapshot Snapshot(OverviewQuota quota)
        {
            var query = new OverviewQuery("bootstrap", TimeZoneInfo.Utc);
            var views = OverviewUsageProjector.Build(query, at, OverviewLedger.Missing, OverviewLedger.Missing, OverviewT3.Missing, quota);
            return new(tracker.Capture(), 1, at, new(views, new(null, null, null, null))
                { QuickLook = QuickLookProjector.Build(quota, null, at, query.Zone) }, "ready", false);
        }
        OverviewSnapshot Transition(OverviewSnapshot snapshot) => snapshot.WithoutAccountsOf(SnapshotSource.Claude, held, at.AddSeconds(5));

        var profile = Profile(actor, org, "claude_enterprise");
        File.WriteAllText(login, profile);
        await Scan("campus0");
        var initial = Snapshot(await Refresh());
        var line = initial.Data.Views.Anthropic.QuotaHistory.Single(l => l.Points.Length != 0);
        Expect(line.Points.Single().At == at.AddMinutes(-8) && initial.Data.Views.Anthropic.Balances.Any(b => b.RemainingPercent == 70),
            "Missing original history or current balance.");
        var first = Ref(Members().Single());
        bool SameMember() => Members() is [var m] && Ref(m) == first;
        File.WriteAllText(settings, "{");
        await signals.RunOnceAsync();
        Expect(signals.GetStatus().Issues.Count > 0 && SameMember(), "A settings read error withdrew the school login.");
        var pending = Transition(initial);
        Expect(pending.AsOf == initial.AsOf && pending.Data.Views.Anthropic.QuotaHistory.Contains(line)
            && pending.Data.Views.Overview.QuotaHistory.Contains(line), "The pending view lost or restamped the last history line.");
        Expect(pending.Data.Views.Overview.Balances.All(b => b.RemainingPercent == null) &&
            pending.Data.QuickLook!.Rows.All(r => r.RemainingPercent == null) && book.Peek(at)?.All(f => f.State != "current") == true,
            "An unreadable login still supplied a current balance.");
        // The number is what was read last, until the settings tell who is there. It goes on without another overview.
        string Card() => string.Join(" ", (book.Peek(at) ?? []).Select(f => $"{f.Slot} {f.Left}:{f.State}" + (f.Hold is null ? "" : "/" + f.Hold)));
        Expect(Card() == "school 70:last/unconfirmed", "An unreadable login took the last number with it: " + Card());
        await Refresh();
        Expect(Card() == "school 70:last/unconfirmed", "An overview that found nobody took the last number with it: " + Card());
        await Scan("campus0");
        Expect(Card() == "school 70:current", "The number was not the current one on recovery before the next overview: " + Card());
        Expect(SameMember(), "The login was missing on recovery before the next overview.");
        var query = new OverviewQuery("bootstrap", TimeZoneInfo.Utc);
        var week = new OverviewQuery("quota-history", TimeZoneInfo.Utc, "anthropic", 7);
        TaskCompletionSource? gate = null;
        var blockWeek = true;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var service = new OverviewSnapshotService(tracker, async (q, now, token) =>
        {
            if (gate is { } blocked && (q == query || blockWeek)) await blocked.Task.WaitAsync(token);
            var quota = await read(now, q.Days, token);
            var views = OverviewUsageProjector.Build(q, now, OverviewLedger.Missing, OverviewLedger.Missing, OverviewT3.Missing, quota);
            return new OverviewRead(views, new(null, null, null, null))
                { QuickLook = QuickLookProjector.Build(quota, null, now, q.Zone), Quota = QuotaFigures.Read(quota, now) };
        }, timeout.Token, accountHeld: held);
        book = service.Quota;
        async Task<OverviewSnapshot> SettledDay()
        {
            gate?.SetResult();
            gate = null;
            service.Get(query);
            while (service.Rebuilding(query)) await Task.Delay(1, timeout.Token);
            return service.Get(query);
        }
        var ready = await SettledDay();
        var original = ready.Data.Views.Anthropic.QuotaHistory.Single(l => l.Points.Length > 0);
        var otherPacket = Snapshot(await read(at, 7, timeout.Token));
        Expect(held("anthropic", original.ScopeKey!, ready.Fence.BootId, ready.ReadIn) == true
            && held("anthropic", original.ScopeKey!, "another-run", ready.ReadIn) == false
            && held("anthropic", original.ScopeKey!, ready.Fence.BootId, ready.ReadIn + 1) == false,
            "A Claude key was accepted outside its original boot or epoch.");
        first = Ref(Members(ready).Single());
        gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await Scan("moved");
        var carried = service.Get(query);
        Expect(carried.Data.Views.Anthropic.QuotaHistory.Contains(original) && SameMember(),
            "A verified move to another instance changed the history reference or withdrew the line.");
        File.WriteAllText(login, "{");
        await signals.RunOnceAsync();
        book.Take(tracker.Capture(), new(["openai"], [], []), at, at);
        var broken = service.Get(query);
        Expect(SameMember() && broken.AsOf == ready.AsOf && broken.Data.Views.Anthropic.QuotaHistory.Contains(original)
            && broken.Data.Views.Overview.Balances.All(b => b.RemainingPercent is null)
            && broken.Data.QuickLook!.Rows.All(r => r.RemainingPercent is null) && book.Peek(at)?.All(f => f.State != "current") == true,
            "A failed read on the new instance lost the verified history or retained the balance.");
        Expect(Card() == "school 70:last/unconfirmed", "A failed read on the new instance took the last number with it: " + Card());
        Expect(Transition(otherPacket).Data.Views.Anthropic.QuotaHistory.SelectMany(l => l.Points).Any(p => p.At == at.AddMinutes(-8)),
            "A packet not requested during the verified move lost the original point when the new instance failed.");
        await SettledDay();

        // Both requests wait across a successful scan with the same empty bindings as the failed scan.
        File.WriteAllText(login, profile);
        await Scan("campus0");
        await SettledDay();
        var initialWeek = await service.GetRangeAsync(week, timeout.Token);
        Expect(initialWeek.Data.Views.Anthropic.QuotaHistory.Any(l => l.Points.Length > 0), "Missing initial week.");
        gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        File.WriteAllText(login, "{");
        await signals.RunOnceAsync();
        book.Take(tracker.Capture(), new(["openai"], [], []), at, at);
        Expect(SameMember(), "An unrelated read withdrew the login during a profile error.");
        var waiting = service.Get(query);
        var after = service.AfterPendingAsync(query, $"{waiting.Fence.BootId}/{waiting.Fence.ScopeEpoch}/{waiting.SnapshotSeq}", timeout.Token);
        var range = service.GetRangeAsync(week, timeout.Token);
        Expect(!after.IsCompleted && !range.IsCompleted && waiting.RefreshPending && waiting.Data.Views.Anthropic.QuotaHistory.Any(l => l.Points.Length > 0),
            "The service dropped history before the profile could be checked.");
        await Scan(null);
        Expect(!after.IsCompleted && !range.IsCompleted && tracker.Capture().ScopeEpoch == waiting.Fence.ScopeEpoch,
            "The profile was not removed within both waits in the same epoch.");
        foreach (var (name, packet) in new[] { ("follow-up", await after), ("range", await range) })
            Expect(packet.Data.Views.Anthropic.QuotaHistory.All(l => l.Points.Length == 0)
                && packet.Data.Views.Overview.QuotaHistory.All(l => l.Provider != "anthropic" || l.Points.Length == 0)
                && Members(packet).Length == 0, $"The {name} returned history after a confirmed departure.");
        Expect(Members().Length == 0, "A successful empty scan after a read error did not withdraw the login.");
        Expect(Card() == "", "A number outlived its login, which was gone for certain within the same epoch: " + Card());
        var departed = service.Get(query);
        Expect(departed.Fence.ScopeEpoch == waiting.Fence.ScopeEpoch && departed.Data.Views.Anthropic.QuotaHistory.All(l => l.Points.Length == 0),
            "A confirmed exit retained old history while the rebuild was blocked in the same epoch.");
        gate.SetResult();
        while (service.Rebuilding(query) || service.Rebuilding(week)) await Task.Delay(1, timeout.Token);
        gate = null;

        // Cross the former 200-key limit between the two slots of one read.
        File.WriteAllText(login, profile);
        for (var i = 1; i < 200; i++)
        {
            await Scan("campus" + i);
            await Refresh();
        }
        Expect(SameMember() && held("anthropic", original.ScopeKey!, ready.Fence.BootId, ready.ReadIn) == false
            && Members(departed) is [var returned]
            && returned.GetProperty("scopeKey").GetString() == Members().Single().GetProperty("scopeKey").GetString(),
            "Signing back in revived the scope key held before a confirmed exit.");
        File.WriteAllText(homeLogin, Profile(Guid.NewGuid().ToString(), Guid.NewGuid().ToString(), "claude_max"));
        await Scan("campus200", "personal");
        var pair = await Refresh();
        var school = pair.Balances.First(b => b.Slot == "school").ScopeKey!;
        var before = tracker.Capture();
        Expect(Members().Length == 2 && book.Peek(at)?.Length == 2, "The two-slot read was incomplete.");
        await Scan("campus200");
        Expect(book.Peek(at) is [{ Slot: "school" }] && SameMember() && held("anthropic", school, before.BootId, before.ScopeEpoch) == true,
            "Taking away the personal login withdrew the school card or history after 201 scopes.");

        await Label("school");
        await Scan("campus200", "personal");
        await Refresh();
        File.WriteAllText(login, "{");
        await Scan("campus200");
        await Refresh();
        Expect(SameMember() && Members().Single().GetProperty("scopeKey").GetString() == school,
            "A labelled but unreadable profile replaced its verified scope or concealed another account's exit.");
        Expect(Card() == "school 70:last/unconfirmed", "What the label still names is not the last number: " + Card());
        File.WriteAllText(login, profile);
        await Scan("campus200");
        Expect(Card() == "school 70:current", "The labelled number was missing on recovery before the next overview: " + Card());
        await Refresh();
        await Scan(null);
        Expect(Members().Length == 0 && Card() == "", "A label retained a departed login: " + Card());
        var offline = await Refresh();
        Expect(offline.Lines.Any(l => l.Points.Any(p => p.UsedPercent == 30)), "The explicitly labelled offline history disappeared.");
        Expect(Members().Length == 0, "Reading labelled offline history signed the account back in.");
        await Label(null);
        await Refresh();
        Expect(Members().Length == 0, "A removed label still supplied a login.");

        File.WriteAllText(login, Profile(actor, org, "claude_team"));
        await Scan("campus200");
        await Label("school");
        await SettledDay();
        var key = Members() is [var labelled] ? labelled.GetProperty("scopeKey").GetString() : null;
        Expect(key is not null, "The team login did not start in the labelled school slot.");
        blockWeek = false;
        gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await Label("personal");
        var bridge = service.Get(query);
        book.Peek(at);
        var relabelled = await service.GetRangeAsync(week, timeout.Token);
        Expect(Members(relabelled) is [var moved] && moved.GetProperty("scopeKey").GetString() == key && moved.GetProperty("slot").GetString() == "personal"
            && relabelled.Data.Views.Anthropic.QuotaHistory.Any(l => l.Points.Length > 0),
            "One scope kept references in two slots after relabelling.");
        var small = service.PeekQuickLook(query);
        var day = service.Get(query);
        Expect(bridge.AsOf == day.AsOf && day.Data.Views.Anthropic.QuotaHistory.All(l => l.Points.Length == 0)
            && day.Data.Views.Overview.Balances.All(b => b.RemainingPercent is null)
            && day.Data.QuickLook!.Rows.All(r => r.RemainingPercent is null)
            && small?.Rows.All(r => r.RemainingPercent is null) == true && book.Peek(at) is [{ Slot: "personal" }],
            "The week confirmed a new slot but the pending day or the small windows still showed the old one.");
        await Label(null);
        book.Peek(at);
        book.Take(tracker.Capture(), QuotaFigures.Read(new([], []), at), at, at);
        Expect(Members().Length == 1, "Missing data alone withdrew a labelled login.");
        await Refresh();
        Expect(Members(relabelled).Length == 0 && book.Peek(at)?.Length == 0,
            "The first missed read prevented withdrawal after a successful read of the empty labels.");
        await SettledDay();

        // Let the day with one broken copy publish before removing the only readable instance.
        int Active() => signals.Store.CapturePools().Bindings!.Logins.Length;
        bool Current(OverviewSnapshot packet, double left) => packet.Data.Views.Anthropic.Balances.Any(b => b.RemainingPercent == left)
            && book.Peek(at) is [{ State: "current" } card] && card.Left == left;
        static bool NoBalance(OverviewSnapshot packet) => packet.Data.Views.Anthropic.Balances.All(b => b.RemainingPercent is null)
            && packet.Data.Views.Overview.Balances.All(b => b.RemainingPercent is null)
            && packet.Data.QuickLook!.Rows.All(r => r.RemainingPercent is null);
        bool Empty(OverviewSnapshot packet) => Members(packet).Length == 0 && NoBalance(packet) && book.Peek(at) is []
            && packet.Data.Views.Anthropic.QuotaHistory.All(l => l.Points.Length == 0)
            && packet.Data.Views.Overview.QuotaHistory.All(l => l.Provider != "anthropic" || l.Points.Length == 0);
        bool Gone(OverviewSnapshot packet) => packet.RefreshPending && Empty(packet);
        var otherSettings = Path.Combine(Directory.CreateDirectory(Path.Combine(otherHome, "userdata")).FullName, "settings.json");
        static object Provider(string directory, string fallback) => new
        {
            driver = "claudeAgent", config = new { homePath = directory },
            environment = new[] { new { name = "CLAUDE_CONFIG_DIR", value = fallback } }
        };

        async Task AliasAfterRelogin()
        {
            File.WriteAllText(homeLogin, Profile(Guid.NewGuid().ToString(), Guid.NewGuid().ToString(), "claude_max", 10, 36));
            await Scan(null, "y");
            var before = await SettledDay();
            var oldRef = Ref(Members(before).Single());
            Expect(oldRef != null && Current(before, 64), "Missing the first login before the alias was added.");

            // The alias is first when the new account's reading is first stored.
            var provider = Provider(home, campus);
            File.WriteAllText(settings, JsonSerializer.Serialize(new { providerInstances = new { alias = provider, y = provider } }));
            File.WriteAllText(homeLogin, "{}");
            await signals.RunOnceAsync();
            Expect(Active() == 0 && Empty(await SettledDay()), "The alias retained the signed-out account.");
            var account = Guid.NewGuid().ToString();
            var organization = Guid.NewGuid().ToString();
            File.WriteAllText(homeLogin, Profile(account, organization, "claude_max", 2, 17));
            await signals.RunOnceAsync();
            var fresh = await SettledDay();
            var reference = Ref(Members(fresh).Single());
            var points = fresh.Data.Views.Anthropic.QuotaHistory.Single().Points;
            Expect(Active() == 2 && signals.GetStatus().Configs.Single().Label == "t3:alias"
                && reference != null && reference != oldRef && points is [{ UsedPercent: 17 }] && Current(fresh, 83),
                "The new account did not start with just its own reading under the alias.");

            await Scan(null, "y");
            var alone = await SettledDay();
            Expect(Active() == 1 && signals.GetStatus().Configs.Single().Label == "t3:y"
                && Members(alone) is [var member] && Ref(member) == reference
                && alone.Data.Views.Anthropic.QuotaHistory.Single().Points.SequenceEqual(points),
                "Removing only the alias changed the remaining login or its history.");
            Expect(alone.Data.Views.Anthropic.Balances.Any(b => b is { State: "active", RemainingPercent: 83 })
                && Current(alone, 83), "Removing only the alias lost the verified 83% balance or current card.");

            // Even the same login and instance name cannot vouch for a different file's observation.
            File.WriteAllText(login, Profile(account, organization, "claude_max", 6, 5));
            await Scan("y");
            var redirected = await SettledDay();
            Expect(Active() == 1 && redirected.Data.Views.Anthropic.Balances.Any(b => b is { UsedPercent: 17, State: "plan_unverified" })
                && NoBalance(redirected) && book.Peek(at)?.All(f => f.State != "current") == true,
                "An unrelated reading from the same account confirmed the removed alias's balance.");
        }
        await AliasAfterRelogin();

        foreach (var step in new[] { "removed", "logout", "both-bad", "reverified", "switch", "recover",
                     "main-first", "other-first", "late", "direct", "late-logout", "late-delete",
                     "redirect", "extra-logout", "extra-delete", "replace" })
        {
            var (x, y) = ("x-" + step, "y-" + step);
            var shared = Guid.NewGuid().ToString();
            var tenant = Guid.NewGuid().ToString();
            var copy = Profile(shared, tenant, "claude_max", minutesAgo: 4, used: 55);
            File.WriteAllText(login, Profile(shared, tenant, "claude_max", minutesAgo: 5, used: 35));
            File.WriteAllText(homeLogin, copy);
            await Scan(x, y);
            var both = await SettledDay();
            var reference = Ref(Members(both).Single());
            var points = both.Data.Views.Anthropic.QuotaHistory.Single().Points;
            Expect(Active() == 2 && reference is not null && Current(both, 45) && points is [{ UsedPercent: 35 }, { UsedPercent: 55 }]
                && points[0].At == at.AddMinutes(-5) && points[1].At == at.AddMinutes(-4),
                "The two instances did not start with one login, both readings and the newer balance.");
            bool Retained(OverviewSnapshot packet) => Members(packet) is [var m] && Ref(m) == reference
                && packet.Data.Views.Anthropic.QuotaHistory is [var history] && history.Points.SequenceEqual(points)
                && history.ScopeKey == m.GetProperty("scopeKey").GetString();

            // Two T3 settings files name the same instance and config. The first
            // name in the directory can also change the config's display label.
            var duplicate = step is "main-first" or "other-first";
            if (duplicate)
            {
                if (step == "other-first") Array.Reverse(t3Homes);
                var provider = Provider(step == "main-first" ? Path.Combine(root, "HOME") : Path.Combine(home, "."), campus);
                var providers = new Dictionary<string, object> { ["alias-" + step] = provider, [y] = provider };
                File.WriteAllText(otherSettings, JsonSerializer.Serialize(new { providerInstances = providers }));
                await signals.RunOnceAsync();
                var mapped = signals.GetStatus().Configs.Single(c => c.Instances.Contains(y));
                Expect(Active() == 3 && mapped.Instances.Count == 2 && mapped.Label == "t3:" + (step == "main-first" ? y : "alias-" + step),
                    $"{step}: the two declarations did not resolve to the same login.");
            }
            File.WriteAllText(homeLogin, "{");
            await signals.RunOnceAsync();
            var partial = await SettledDay();
            Expect(Active() == 1 && signals.GetStatus().Configs.Count(c => c.Exists && c.Issue != null) == 1
                && partial.RefreshState == "ready" && Retained(partial), "The partial scan lost the shared login.");

            gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var handoff = step is "late" or "direct" or "late-logout" or "late-delete";
            if (handoff)
            {
                // Y has already failed. Hand it to the other home with or without
                // an overlapping scan. X stays live until the handoff is complete.
                var one = signals.Store.CapturePools().Bindings;
                var providers = new Dictionary<string, object> { [y] = Provider(Path.Combine(home, "."), campus) };
                File.WriteAllText(otherSettings, JsonSerializer.Serialize(new { providerInstances = providers }));
                if (step != "direct")
                {
                    await signals.RunOnceAsync();
                    Expect(ReferenceEquals(one, signals.Store.CapturePools().Bindings) && Retained(service.Get(query)),
                        $"{step}: adding the second mapping changed the live binding or history.");
                }
                await Scan(x);
                Expect(ReferenceEquals(one, signals.Store.CapturePools().Bindings)
                    && signals.GetStatus().Configs.Single(c => c.Instances.Contains(y)) is { Exists: true, Issue: not null },
                    $"{step}: Y did not stay unreadable while the other home took over.");
                if (step is "late-logout" or "late-delete")
                {
                    if (step == "late-delete") File.Delete(homeLogin);
                    else File.WriteAllText(homeLogin, "{}");
                    await signals.RunOnceAsync();
                    var departedY = signals.GetStatus().Configs.Single(c => c.Instances.Contains(y));
                    Expect(step == "late-delete" ? !departedY.Exists : departedY is { Exists: true, AccountHash: null, Issue: null },
                        $"{step}: missing departure evidence.");
                    File.WriteAllText(homeLogin, "{");
                    await Scan(null);
                    Expect(Gone(service.Get(query)), $"{step}: a later read error revived the departed login.");
                    Expect(Empty(await SettledDay()), $"{step}: the rebuilt day retained a departed login.");
                    File.WriteAllText(otherSettings, "{}");
                    continue;
                }
            }
            if (duplicate)
            {
                File.WriteAllText(otherSettings, "{}");
                await signals.RunOnceAsync();
                Expect(Active() == 1 && signals.GetStatus().Configs.Any(c => c.Label == "t3:" + y && c.Issue != null),
                    $"{step}: the original mapping did not remain after the redundant one was removed.");
                if (step == "other-first") Array.Reverse(t3Homes);
            }
            if (step == "redirect")
            {
                var target = Directory.CreateDirectory(Path.Combine(root, "replacement")).FullName;
                File.WriteAllText(Path.Combine(target, ".claude.json"), "{");
                var providers = new Dictionary<string, object> { [y] = Provider(target, home) };
                File.WriteAllText(settings, JsonSerializer.Serialize(new { providerInstances = providers }));
                await signals.RunOnceAsync();
                Expect(Active() == 0 && Gone(service.Get(query)), "An unreadable replacement directory inherited the old login.");
                Expect(Empty(await SettledDay()), "The rebuilt day retained a login from the previous directory.");
                continue;
            }
            if (step is "removed" or "logout" or "both-bad" or "reverified")
            {
                if (step == "both-bad")
                {
                    File.WriteAllText(login, "{");
                    await signals.RunOnceAsync();
                    Expect(Active() == 0 && Retained(service.Get(query)), "Two failed copies lost the shared history.");
                }
                // Nobody asks the host between these scans. The good copy can keep
                // the same binding and epoch while the broken copy signs out.
                if (step == "logout") File.WriteAllText(homeLogin, "{}");
                await Scan(x, step == "logout" ? y : null);
                var departedCopy = signals.GetStatus().Configs.SingleOrDefault(c => c.Instances.Contains(y));
                Expect(step == "logout" ? departedCopy is { Exists: true, AccountHash: null, Issue: null } : departedCopy is null,
                    $"{step}: the scan did not confirm the departure of the second copy.");
                if (step != "both-bad")
                    Expect(Active() == 1 && tracker.Capture().ScopeEpoch == partial.Fence.ScopeEpoch,
                        $"{step}: the first copy did not remain verified in the same epoch.");
                // A new instance can be verified and become unreadable before
                // the host has ever seen it. Later the original copy returns.
                var remaining = step == "reverified" ? y + "-new" : y;
                if (step == "reverified")
                {
                    File.WriteAllText(homeLogin, copy);
                    await Scan(x, remaining);
                    Expect(Active() == 2, "The new copy was not verified.");
                }
                File.WriteAllText(homeLogin, "{");
                await Scan(null, remaining);
                if (step != "reverified")
                {
                    Expect(Active() == 0 && Gone(service.Get(query)), $"{step}: a later read error revived the departed copy's history.");
                    Expect(Empty(await SettledDay()), $"{step}: the rebuilt day retained a departed member.");
                    continue;
                }
            }
            else if (step == "switch")
            {
                File.WriteAllText(login, "{");
                var other = Profile(Guid.NewGuid().ToString(), Guid.NewGuid().ToString(), "claude_enterprise", minutesAgo: 2, used: 20);
                File.WriteAllText(homeLogin, other);
                await signals.RunOnceAsync();
                var switched = await service.GetRangeAsync(week, timeout.Token);
                var members = Members(switched);
                var schoolRef = Ref(members.Single(m => m.GetProperty("slot").GetString() == "school"));
                Expect(members.Length == 2 && members.Any(m => Ref(m) == reference) && schoolRef != reference
                    && service.Get(query).Data.Views.Anthropic.QuotaHistory.Single().Points.SequenceEqual(points),
                    "The verified replacement displaced the unreadable first copy's history.");
                File.WriteAllText(homeLogin, "{");
                await Scan(null, y);
                bool OnlySchool(OverviewSnapshot p) => Members(p) is [var row] && Ref(row) == schoolRef && NoBalance(p)
                    && p.Data.Views.Anthropic.QuotaHistory.All(l => l.Points.Length == 0)
                    && p.Data.Views.Overview.QuotaHistory.All(l => l.Provider != "anthropic" || l.Points.Length == 0)
                    && book.Peek(at) is [{ Slot: "school", Owner: { } owner, Left: 80, State: "last", Hold: "unconfirmed" } card]
                    && book.ClaudeHistoryReference(owner) == schoolRef && card.ScopeKey == row.GetProperty("scopeKey").GetString();
                Expect(OnlySchool(service.Get(query)), "Only the replacement's unconfirmed 80% should remain after a failed read: " + Card());
                Expect(OnlySchool(await SettledDay()), "Only the replacement's unconfirmed 80% should remain after rebuild: " + Card());
                File.WriteAllText(homeLogin, other);
                await signals.RunOnceAsync();
                var back = await SettledDay();
                Expect(Members(back) is [var row] && Ref(row) == schoolRef && Current(back, 80),
                    "Recovery did not restore the last verified account and balance.");
                await Scan(null);
                Expect(Empty(await SettledDay()), "The last school login survived removal.");
                continue;
            }
            else await Scan(null, handoff ? null : y);
            var unknown = service.Get(query);
            Expect(Active() == 0 && signals.GetStatus().Configs is [{ Exists: true, Issue: not null }] && unknown.RefreshPending,
                "The remaining instance was not awaiting verification.");
            Expect(Retained(unknown), $"{step}: removing the readable copy withdrew history before the other copy could be checked.");
            Expect(NoBalance(unknown) && book.Peek(at)?.All(f => f.State != "current") == true,
                "The unreadable copy still supplied a current balance or card.");

            if (handoff)
            {
                await signals.RunOnceAsync();
                var repeated = service.Get(query);
                Expect(Active() == 0 && Retained(repeated) && NoBalance(repeated)
                    && book.Peek(at) is [{ Slot: "personal", Owner: { } owner, Left: 45, State: "last", Hold: "unconfirmed" }]
                    && book.ClaudeHistoryReference(owner) == reference,
                    $"{step}: another failed read should retain the same login's unconfirmed 45%: " + Card());
            }
            if (step == "main-first")
            {
                File.WriteAllText(otherSettings, "{");
                await Scan(null);
                Expect(Gone(service.Get(query)), "An error in the removed mapping revived its former login.");
                await SettledDay();
                File.WriteAllText(otherSettings, "{}");
                continue;
            }
            if (step is "extra-logout" or "extra-delete")
            {
                // The settings failed, but the same file is still visible under a numbered label.
                File.WriteAllText(settings, "{");
                extra.Add(home);
                await signals.RunOnceAsync();
                Expect(signals.GetStatus().Configs is [{ Label: "env:1", Issue: not null }] && Retained(service.Get(query)),
                    $"{step}: a settings error lost the unreadable config.");
                extra.Insert(0, campus);
                await signals.RunOnceAsync();
                Expect(signals.GetStatus().Configs is [_, { Label: "env:2", Issue: not null }] && Retained(service.Get(query)),
                    $"{step}: renumbering the same config withdrew the login.");
                if (step == "extra-delete") File.Delete(homeLogin);
                else File.WriteAllText(homeLogin, "{}");
                await signals.RunOnceAsync();
                Expect(Gone(service.Get(query)), $"{step}: a settings error concealed the departure seen in the original file.");
                Expect(Empty(await SettledDay()), $"{step}: the departure did not survive rebuilding the day.");
                extra.Clear();
                continue;
            }
            var replace = step == "replace";
            File.WriteAllText(homeLogin, replace
                ? Profile(Guid.NewGuid().ToString(), Guid.NewGuid().ToString(), "claude_max", minutesAgo: 1, used: 10) : copy);
            await Scan(null, handoff ? null : y);
            var resumed = service.Get(query);
            Expect(replace ? Gone(resumed) : resumed.RefreshPending && Retained(resumed),
                replace ? "A replacement kept the former login." : $"{step}: recovery lost the original points or reference before publication.");
            var rebuilt = await SettledDay();
            if (replace)
                Expect(Members(rebuilt) is [var next] && Ref(next) is { } newRef && newRef != reference && Current(rebuilt, 90)
                    && rebuilt.Data.Views.Anthropic.QuotaHistory.Single().Points is [{ UsedPercent: 10 }],
                    "The replacement did not get its own reference, reading and balance.");
            else
                Expect(Retained(rebuilt) && Current(rebuilt, 45), "The rebuilt day did not restore the same login and balance.");

            gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            // An unreadable, unrelated T3 home cannot keep this login alive.
            if (replace) File.WriteAllText(otherSettings, "{");
            if (handoff) File.WriteAllText(otherSettings, "{}");
            await Scan(null);
            Expect(Gone(service.Get(query)), $"{step}: removing the final instance did not immediately withdraw the login and its readings.");
            await SettledDay();
        }
        if (failures.Count > 0) throw new InvalidOperationException(string.Join(Environment.NewLine, failures));
    }
}
