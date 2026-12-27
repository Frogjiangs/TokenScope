using System.Text.Json;
using TokenScope.Core.Analytics;
using TokenScope.Core.Domain;
using TokenScope.Core.Hosting;

internal static class QuickLookSpecs
{
    private static void Check(bool ok, string detail)
    {
        if (!ok) throw new InvalidOperationException(detail);
    }
    internal static async Task RunAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var at = now.AddSeconds(-10);
        var reset = now.AddHours(2);
        var until = at.AddMinutes(15);
        var week = new QuotaWindowStatus("primary", 97, 10080, reset, "pro", "codex_jsonl",
            at, at, false, false, false, ProvenanceGrade.OfficialLive) { AccountKey = "never-public" };
        var shortWindow = week with { WindowMinutes = 300, WindowName = "secondary", UsedPercent = 30 };
        OverviewBalance B(string provider, string? slot, string pool, double left, string state = "active") =>
            new(provider, "private-" + slot, slot, pool, null, at, reset, 100 - left, left,
                null, null, [], state, "native", until, []);
        var personal = B("anthropic", "personal", "a", 0);
        var school = B("anthropic", "school", "b", 17);
        var google = B("google", null, "c", 99.99, "observed");
        var other = google with { PoolKey = "d", RemainingPercent = 5, UsedPercent = 95 };
        OverviewLine L(OverviewBalance b, OverviewHistoryPool tags) =>
            new(b.Provider, b.ScopeKey, b.PoolKey, [], []) { Pool = tags };
        OverviewQuota source = new([personal, school, google, other], [
            L(personal, new("personal", "five_hour")), L(school, new("school", "weekly_all")),
            L(google, new(GroupName: "Gemini Models", WindowSeconds: 604800)),
            L(other, new(GroupName: "Claude and GPT", WindowSeconds: 18000))
        ]) { CodexWindows = [week, shortWindow] };
        var today = new OverviewPeriod("today", at.AddHours(-1), now, 742, null, [], "partial", []);
        QuickLookSnapshot Look(OverviewQuota q) => QuickLookProjector.Build(q, today, now, TimeZoneInfo.Utc);
        var unused = personal with { ResetAt = null, UsedPercent = 0, RemainingPercent = 100 };
        var idle = Look(source with { Balances = [unused] });
        Check(idle.Rows.Single(r => r.Provider == "anthropic") is
                { RemainingPercent: 100, State: "current", ResetAt: null }
            && idle.At(until).Rows.Single(r => r.Provider == "anthropic") is
                { RemainingPercent: null, PreviousPercent: 100, State: "expired" }
            && Look(source with { Balances = [unused with { RemainingPercent = null }] })
                .Rows.Single(r => r.Provider == "anthropic").RemainingPercent is null,
            "A verified unused window needs a valid reading, not a guessed reset or permanent balance.");
        var snapshot = Look(source);
        Check(snapshot.Rows.Length == 5 && snapshot.Rows[0] is { Minutes: 300, WindowName: "secondary", RemainingPercent: 70 }
            && snapshot.Rows[1] is { Minutes: 10080, WindowName: "primary", RemainingPercent: 3 },
            "The two Codex windows must be compared by duration, not primary/secondary order.");
        Check(snapshot.Rows[2] is { Slot: "personal", RemainingPercent: 0, State: "current" }
            && snapshot.Rows[3] is { Slot: "school", RemainingPercent: 17 }
            && snapshot.Rows[4] is { Provider: "google", RemainingPercent: 99.99 }
            && snapshot.DeepSeekToday == 742 && snapshot.DeepSeekCoverage == "partial",
            "Missing or duplicate account balances, wrong Gemini group or lost partial usage.");
        Check(!JsonSerializer.Serialize(snapshot).Contains("private-") &&
            !JsonSerializer.Serialize(snapshot).Contains("never-public"), "Raw identifiers escaped the quick look.");
        var elapsed = snapshot.At(until);
        Check(elapsed.Rows.All(x => x.RemainingPercent is null && x.PreviousPercent is not null)
            && snapshot.Rows.All(x => x.RemainingPercent.HasValue),
            "Expiry must withdraw current balances without mutating the shared snapshot.");
        Check(snapshot.At(snapshot.DayEndsAt).DeepSeekToday is null, "Yesterday's tokens crossed local midnight.");
        var gap = Look(source with { CodexWindows = [
            week with { IsLastGood = true }, shortWindow with { HasConflict = true }] });
        Check(gap.Rows[0] is { State: "conflict", RemainingPercent: null, PreviousPercent: null }
            && gap.Rows[1] is { State: "expired", RemainingPercent: null, PreviousPercent: 3 },
            "A conflicting or last-good reading was still offered as usable.");
        var anonymous = Look(source with { CodexWindows = [week with { AccountKey = null }] });
        Check(anonymous.Rows[0] is { State: "local", RemainingPercent: 3 }, "An anonymous receipt became an account.");
        var two = google with { ScopeKey = "private-second", RemainingPercent = 42, UsedPercent = 58 };
        var split = Look(source with { Balances = [..source.Balances, two],
            Lines = [..source.Lines, L(two, new(GroupName: "Gemini Models", WindowSeconds: 604800))] });
        Check(split.Rows.Where(r => r.Provider == "google").Select(r => r.Slot).Distinct().Count() == 2,
            "Two Google accounts collapsed into one.");
        var tracker = new SnapshotRevisionTracker("quick-look");
        var reads = 0;
        var query = new OverviewQuery("bootstrap", TimeZoneInfo.Utc);
        var service = new OverviewSnapshotService(tracker, (q, instant, _) =>
        {
            Interlocked.Increment(ref reads);
            return Task.FromResult(OverviewRead.Empty(q, instant) with { QuickLook = snapshot });
        }, default);
        Check(service.PeekQuickLook(query) is null && reads == 0, "Peeking started a cold read.");
        service.Prewarm(query);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (service.PeekQuickLook(query) is null) await Task.Delay(10, deadline.Token);
        for (var i = 0; i < 20; i++) Check(service.PeekQuickLook(query)?.DeepSeekToday == 742, "Missing shared view.");
        Check(reads == 1 && !service.ViewerSeenWithin(TimeSpan.FromSeconds(1)),
            "The tray started another ledger read or changed normal background pacing.");
        var epoch = tracker.Capture();
        var update = QuotaAssessmentPolicy.Assess([week with { UsedPercent = 100 }], null, null,
            ProvenanceGrade.OfficialLive, now);
        var notifications = 0;
        service.CurrentWindowsChanged += () => notifications++;
        service.PublishCurrentWindows(epoch, DateTimeOffset.UtcNow, update);
        service.PublishCurrentWindows(epoch, DateTimeOffset.UtcNow, update);
        var pushed = service.PeekWindowUpdate();
        Check(notifications == 1 && pushed is not null && pushed.ScopeEpoch == epoch.ScopeEpoch &&
            pushed.BootId == epoch.BootId && pushed.Rows.Single().RemainingPercent == 0 &&
            pushed.Rows.Single().Provider == "openai" && reads == 1, "Stream projected extra, duplicate or stale readings.");
        var changed = service.PeekQuickLook(query)!;
        Check(changed.Rows.Single(r => r.Provider == "openai").RemainingPercent == 0 &&
            changed.Rows.Single(r => r.Provider == "google").RemainingPercent == 99.99 &&
            changed.AsOf == snapshot.AsOf && changed.DeepSeekToday == 742 && reads == 1,
            "A live receipt failed to replace the entire group or re-dated another provider.");
        tracker.Advance(SnapshotSource.None, scopeChanged: true);
        service.PublishCurrentWindows(epoch, DateTimeOffset.UtcNow, update);
        Check(service.PeekQuickLook(query) is { Rows.Length: 0, DeepSeekToday: 742 },
            "The previous account survived a scope change, or what was used did not.");
        Check(service.PeekWindowUpdate() is null && notifications == 1, "An old update crossed the account fence.");

        // A later as-of can still carry an older observation. Native peeks and
        // streamed window groups must keep the newer per-window reading whole.
        var guardOld = now.AddSeconds(-100);
        var guardBase = now.AddSeconds(-90);
        var guardAt = now.AddSeconds(-85);
        var guardLate = now.AddSeconds(-70);
        var guardNewObs = now.AddSeconds(-60);
        var guardNewAt = now.AddSeconds(-55);
        var guardConflictObs = now.AddSeconds(-50);
        var guardConflictAt = now.AddSeconds(-45);
        var guardWithdrawAt = now.AddSeconds(-30);
        var guardStaleAfterWithdraw = now.AddSeconds(-20);
        var guardReviveObs = now.AddSeconds(-15);
        var guardReviveAt = now.AddSeconds(-10);
        var guardReset = now.AddHours(2);
        var guardGoogle = new QuickLookRow("google", "gemini-1", 604800, "antigravity", "current",
            99.99, null, guardBase, guardReset, now.AddMinutes(30));
        var baseLook = GuardLook(guardAt, GuardWindow("primary", 10080, 60, guardBase, guardReset));
        var guardLook = baseLook with { Rows = [.. baseLook.Rows, guardGoogle] };
        using var guardStop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var (guardTracker, guardService, guardQuery, guardReads) = await StartGuardAsync(guardLook, guardStop.Token);
        var guardEpoch = guardTracker.Capture();
        var guardNotifications = 0;
        guardService.CurrentWindowsChanged += () => guardNotifications++;
        Check(guardService.PeekQuickLook(guardQuery) is { } initial &&
            initial.Rows.Single(r => r.Provider == "openai") is { RemainingPercent: 40, WindowName: "primary" } &&
            initial.Rows.Single(r => r.Provider == "google").ObservedAt == guardGoogle.ObservedAt &&
            !JsonSerializer.Serialize(initial).Contains("guard-account"),
            "The synthetic bootstrap quick look is not the expected 40 percent reading.");

        var oldAssessment = QuotaAssessmentPolicy.Assess(
            [GuardWindow("primary", 10080, 30, guardOld, guardReset)], null, null,
            ProvenanceGrade.OfficialLive, guardLate);
        guardService.PublishCurrentWindows(guardEpoch, guardLate, oldAssessment);
        var lateOld = guardService.PeekQuickLook(guardQuery)!;
        Check(lateOld.Rows.Single(r => r.Provider == "openai") is { RemainingPercent: 40, WindowName: "primary" } &&
            lateOld.Rows.Single(r => r.Provider == "google").ObservedAt == guardGoogle.ObservedAt &&
            lateOld.AsOf == guardLook.AsOf && guardService.PeekWindowUpdate() is null &&
            guardNotifications == 0 && guardReads[0] == 1,
            "A later as-of carrying an older 70 percent window rewound the 40 percent reading.");

        var mixed = QuotaAssessmentPolicy.Assess([
            GuardWindow("primary", 10080, 30, guardOld, guardReset),
            GuardWindow("secondary", 300, 20, guardNewObs, guardReset)
        ], null, null, ProvenanceGrade.OfficialLive, guardLate);
        guardService.PublishCurrentWindows(guardEpoch, guardLate, mixed);
        var afterMixed = guardService.PeekQuickLook(guardQuery)!;
        Check(afterMixed.Rows.Count(r => r.Provider == "openai") == 1 &&
            afterMixed.Rows.Single(r => r.Provider == "openai") is { RemainingPercent: 40, WindowName: "primary" } &&
            guardService.PeekWindowUpdate() is null && guardNotifications == 0,
            "A late old primary stitched a newer sibling window into the reading.");

        var genuine = QuotaAssessmentPolicy.Assess([
            GuardWindow("primary", 10080, 70, guardNewObs, guardReset),
            GuardWindow("secondary", 300, 20, guardNewObs, guardReset)
        ], null, null, ProvenanceGrade.OfficialLive, guardNewAt);
        guardService.PublishCurrentWindows(guardEpoch, guardNewAt, genuine);
        var updated = guardService.PeekQuickLook(guardQuery)!;
        var pushedNew = guardService.PeekWindowUpdate();
        Check(updated.Rows.Single(r => r is { Provider: "openai", WindowName: "primary" }) is { RemainingPercent: 30 } &&
            updated.Rows.Single(r => r is { Provider: "openai", WindowName: "secondary" }) is { RemainingPercent: 80 } &&
            updated.Rows.Single(r => r.Provider == "google").ObservedAt == guardGoogle.ObservedAt &&
            updated.AsOf == guardLook.AsOf && guardNotifications == 1 && guardReads[0] == 1 &&
            pushedNew is not null && pushedNew.AsOf == guardNewAt && pushedNew.Rows.Length == 2 &&
            pushedNew.BootId == guardEpoch.BootId && pushedNew.ScopeEpoch == guardEpoch.ScopeEpoch,
            "A genuinely newer window group did not take effect.");

        var lateMixed = QuotaAssessmentPolicy.Assess([
            GuardWindow("primary", 10080, 30, guardOld, guardReset),
            GuardWindow("secondary", 300, 5, guardConflictObs, guardReset)
        ], null, null, ProvenanceGrade.OfficialLive, guardConflictAt);
        guardService.PublishCurrentWindows(guardEpoch, guardConflictAt, lateMixed);
        var heldUpdated = guardService.PeekQuickLook(guardQuery)!;
        Check(heldUpdated.Rows.Single(r => r is { Provider: "openai", WindowName: "primary" }) is { RemainingPercent: 30 } &&
            heldUpdated.Rows.Single(r => r is { Provider: "openai", WindowName: "secondary" }) is { RemainingPercent: 80 } &&
            guardService.PeekWindowUpdate()?.AsOf == guardNewAt && guardNotifications == 1,
            "A late old primary with a newer sibling overwrote the committed window group.");

        var conflictUpdate = QuotaAssessmentPolicy.Assess(
            [GuardWindow("primary", 10080, 30, guardConflictObs, guardReset, conflict: true)], null, null,
            ProvenanceGrade.OfficialLive, guardConflictAt);
        guardService.PublishCurrentWindows(guardEpoch, guardConflictAt, conflictUpdate);
        Check(guardService.PeekQuickLook(guardQuery)!.Rows.Single(r => r.Provider == "openai") is
            { State: "conflict", RemainingPercent: null } && guardNotifications == 2,
            "A newer conflict was not accepted.");
        guardService.PublishCurrentWindows(guardEpoch, guardWithdrawAt, oldAssessment);
        Check(guardService.PeekQuickLook(guardQuery)!.Rows.Single(r => r.Provider == "openai") is
            { State: "conflict", RemainingPercent: null } && guardNotifications == 2,
            "An older balance replaced a newer conflict.");

        guardService.PublishCurrentWindows(guardEpoch, guardWithdrawAt, QuotaAssessment.Empty);
        var withdrawn = guardService.PeekQuickLook(guardQuery)!;
        var withdrawUpdate = guardService.PeekWindowUpdate();
        Check(withdrawn.Rows.All(r => r.Provider != "openai") &&
            withdrawn.Rows.Single(r => r.Provider == "google").ObservedAt == guardGoogle.ObservedAt &&
            withdrawn.AsOf == guardLook.AsOf && guardNotifications == 3 &&
            withdrawUpdate is not null && withdrawUpdate.AsOf == guardWithdrawAt && withdrawUpdate.Rows.Length == 0,
            "An explicit empty group failed to withdraw the openai rows.");
        guardService.PublishCurrentWindows(guardEpoch, guardStaleAfterWithdraw, oldAssessment);
        Check(guardService.PeekQuickLook(guardQuery)!.Rows.All(r => r.Provider != "openai") &&
            guardService.PeekWindowUpdate() is { Rows.Length: 0 } && guardNotifications == 3,
            "An older balance resurrected a withdrawn window group.");
        var revive = QuotaAssessmentPolicy.Assess(
            [GuardWindow("primary", 10080, 40, guardReviveObs, guardReset)], null, null,
            ProvenanceGrade.OfficialLive, guardReviveAt);
        guardService.PublishCurrentWindows(guardEpoch, guardReviveAt, revive);
        Check(guardService.PeekQuickLook(guardQuery)!.Rows.Single(r => r.Provider == "openai") is
            { RemainingPercent: 60, WindowName: "primary" } && guardNotifications == 4,
            "A genuinely newer reading after a withdrawal did not take effect.");

        // A slow secondary channel can legitimately have no usable window.
        // Its old timestamp must not veto a fresh primary after restart or reset.
        var withMissing = QuotaAssessmentPolicy.Assess([
            GuardWindow("primary", 10080, 64, now.AddSeconds(-4), guardReset),
            GuardWindow("secondary", 0, 0, now.AddDays(-25), now.AddDays(-24)) with { ResetsAt = null }
        ], null, null, ProvenanceGrade.OfficialLive, now.AddSeconds(-2));
        var (coldTracker, coldService, coldQuery, _) = await StartGuardAsync(GuardLook(guardAt), guardStop.Token);
        coldService.PublishCurrentWindows(coldTracker.Capture(), now.AddSeconds(-2), withMissing);
        var coldGroup = coldService.PeekQuickLook(coldQuery)!;
        var coldWorked = coldGroup.Rows.Single() is { WindowName: "primary", RemainingPercent: 36 };
        guardService.PublishCurrentWindows(guardEpoch, now.AddSeconds(-7), QuotaAssessment.Empty);
        guardService.PublishCurrentWindows(guardEpoch, now.AddSeconds(-6), QuotaAssessment.Empty);
        guardService.PublishCurrentWindows(guardEpoch, now.AddSeconds(-2), withMissing);
        var revivedGroup = guardService.PeekQuickLook(guardQuery)!;
        var revivedOk = revivedGroup.Rows.Any(r => r is { WindowName: "primary", RemainingPercent: 36 }) &&
            revivedGroup.Rows.All(r => r.WindowName != "secondary" || r.RemainingPercent == null);
        Check(coldWorked && revivedOk,
            $"A stale zero-minute secondary blocked a new primary. Cold={coldWorked} after withdrawal={revivedOk}.");

        var expiredLook = GuardLook(guardAt, GuardWindow("primary", 10080, 60, guardBase, guardReset, stale: true));
        var (expiredTracker, expiredService, expiredQuery, expiredReads) = await StartGuardAsync(expiredLook, guardStop.Token);
        expiredService.PublishCurrentWindows(expiredTracker.Capture(), guardLate, oldAssessment);
        Check(expiredService.PeekQuickLook(expiredQuery)!.Rows.Single() is
            { Provider: "openai", State: "expired", RemainingPercent: null, PreviousPercent: 40 } &&
            expiredService.PeekWindowUpdate() is null && expiredReads[0] == 1,
            "An older balance replaced a newer expired reading.");

        var zeroLook = GuardLook(guardAt, GuardWindow("primary", 10080, 100, guardBase, guardReset));
        var (zeroTracker, zeroService, zeroQuery, zeroReads) = await StartGuardAsync(zeroLook, guardStop.Token);
        zeroService.PublishCurrentWindows(zeroTracker.Capture(), guardLate, oldAssessment);
        Check(zeroService.PeekQuickLook(zeroQuery)!.Rows.Single() is
            { Provider: "openai", RemainingPercent: 0 } &&
            zeroService.PeekWindowUpdate() is null && zeroReads[0] == 1,
            "An older balance replaced a newer true zero reading.");

        var stagedTracker = new SnapshotRevisionTracker("quick-look-peek");
        var stagedReads = 0;
        var stagedQuery = new OverviewQuery("bootstrap", TimeZoneInfo.Utc);
        var stagedService = new OverviewSnapshotService(stagedTracker, (q, instant, _) =>
        {
            Interlocked.Increment(ref stagedReads);
            return Task.FromResult(OverviewRead.Empty(q, instant) with { QuickLook = guardLook });
        }, default);
        stagedService.PublishCurrentWindows(stagedTracker.Capture(), guardLate, oldAssessment);
        Check(stagedService.PeekWindowUpdate() is { } staged && staged.Rows.Single().RemainingPercent == 70,
            "The synthetic late old group was not staged before the bootstrap read.");
        stagedService.Prewarm(stagedQuery);
        while (stagedService.PeekQuickLook(stagedQuery)?.AsOf != guardLook.AsOf)
            await Task.Delay(10, guardStop.Token);
        var merged = stagedService.PeekQuickLook(stagedQuery)!;
        Check(merged.AsOf == guardLook.AsOf &&
            merged.Rows.Single(r => r.Provider == "openai") is { RemainingPercent: 40, WindowName: "primary" } &&
            merged.Rows.Single(r => r.Provider == "google").ObservedAt == guardGoogle.ObservedAt &&
            stagedReads == 1,
            "Peek merged a late older window group over a newer bootstrap reading.");
    }

    private static QuotaWindowStatus GuardWindow(string name, int minutes, double used, DateTimeOffset observed,
        DateTimeOffset reset, bool stale = false, bool conflict = false) =>
        new(name, used, minutes, reset, "pro", QuotaSources.CodexLocalJsonl, observed, observed,
            stale, false, conflict, ProvenanceGrade.OfficialLive) { AccountKey = "guard-account" };

    private static QuickLookSnapshot GuardLook(DateTimeOffset at, params QuotaWindowStatus[] windows) =>
        QuickLookProjector.Build(new OverviewQuota([], []) { CodexWindows = windows }, null, at, TimeZoneInfo.Utc);

    private static async Task<(SnapshotRevisionTracker Tracker, OverviewSnapshotService Service, OverviewQuery Query, int[] Reads)>
        StartGuardAsync(QuickLookSnapshot bootstrap, CancellationToken token)
    {
        var tracker = new SnapshotRevisionTracker("quick-look-guard");
        var reads = new int[1];
        var query = new OverviewQuery("bootstrap", TimeZoneInfo.Utc);
        var service = new OverviewSnapshotService(tracker, (q, instant, _) =>
        {
            Interlocked.Increment(ref reads[0]);
            return Task.FromResult(OverviewRead.Empty(q, instant) with { QuickLook = bootstrap });
        }, default);
        service.Prewarm(query);
        while (service.PeekQuickLook(query)?.AsOf != bootstrap.AsOf) await Task.Delay(10, token);
        return (tracker, service, query, reads);
    }
}
