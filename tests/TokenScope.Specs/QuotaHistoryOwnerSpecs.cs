using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Collectors;
using TokenScope.Core.Domain;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;

internal static class QuotaHistoryOwnerSpecs
{
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web)
    {
        DictionaryKeyPolicy = JsonNamingPolicy.CamelCase
    };

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    public static async Task RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("quota-owners-");
        try
        {
            var now = DateTimeOffset.UtcNow;
            var start = DateTimeOffset.FromUnixTimeSeconds(now.ToUnixTimeSeconds() / 60 * 60).AddMinutes(-8);
            var a = start.AddSeconds(2).AddTicks(1234);
            var b = start.AddSeconds(35);
            var later = start.AddMinutes(2);
            var end = start.AddMinutes(7);
            var keyA = CodexRateLimitObservationExtractor.AccountScopeHash("fixture-A");
            var keyB = CodexRateLimitObservationExtractor.AccountScopeHash("fixture-B");
            Require(keyA != keyB, "Fixture identities collided.");
            var reset = start.AddHours(3).ToUnixTimeSeconds();

            async Task<TelemetryRepository> Open(string name)
            {
                var repository = new TelemetryRepository(Path.Combine(root.FullName, name + ".db"));
                await repository.InitializeAsync(runAccountingQualityDiagnostic: false);
                return repository;
            }

            CodexQuotaFetchResult Poll(DateTimeOffset at, string id, char? scope, bool both = false, int used = 42,
                bool secondaryOnly = false, int secondaryUsed = 18, long? resetAt = null)
            {
                var primary = new { usedPercent = used, windowDurationMins = 300, resetsAt = resetAt ?? reset };
                var secondary = new { usedPercent = secondaryUsed, windowDurationMins = 10080, resetsAt = (resetAt ?? reset) + 86400 };
                var json = JsonSerializer.Serialize(new
                {
                    accountId = id,
                    rateLimitsByLimitId = new { codex = new { planType = "pro",
                        primary = secondaryOnly ? null : primary, secondary = both || secondaryOnly ? secondary : null } },
                    rateLimits = new { limitId = "premium", planType = "pro", primary }
                });
                var native = CodexRateLimitObservationExtractor.ExtractFromAppServerResult(json, at, now);
                return CodexAppServerQuotaClient.ParseRateLimitsResult(json, at) with
                {
                    AccountScopeHash = scope is char ch ? new string(ch, 64) : null,
                    AccountScopeProvenance = scope is null ? null : TelemetryRepository.AccountReadEmailScopeSourceV12,
                    RateLimitObservations = native.Observations, RateLimitAccountLinks = native.AccountLinks
                };
            }

            static Task Collect(TelemetryRepository db, CodexQuotaFetchResult input) =>
                new CodexQuotaCollector(db, _ => Task.FromResult(input)).CollectOnceAsync();

            async Task<QuotaAssessment> Live(TelemetryRepository db) =>
                (await db.GetDashboardLiveSnapshotAsync()).Codex.QuotaAssessment;

            Task<QuotaHistorySnapshot> Read(TelemetryRepository db) => ReadAsync(db, 1, end);

            // A run binds only app-server readings in this snapshot, in this window and this full series.
            void Check(QuotaHistorySnapshot history, params (DateTimeOffset Time, string Slot, string? Owner)[] expected)
            {
                Require(history.Points.Count == expected.Length, "History lost or duplicated a minute.");
                var body = JsonSerializer.SerializeToElement(history, Wire);
                var hasRuns = body.TryGetProperty("accountRuns", out var entries);
                Require(hasRuns && entries.ValueKind == JsonValueKind.Array, "Missing accountRuns.");
                foreach (var run in entries.EnumerateArray())
                    Require(run.EnumerateObject().Count() == 7 && run.GetProperty("resetTimes").GetArrayLength() == 0,
                        "Unexpected run fields or reset.");
                foreach (var (time, slot, owner) in expected)
                {
                    var p = history.Points.Single(x => x.ObservedAt == time && x.WindowName == slot);
                    var matches = entries.EnumerateArray().Where(r =>
                        r.GetProperty("windowName").GetString() == slot &&
                        r.GetProperty("seriesKey").GetString() == p.SeriesKey &&
                        r.GetProperty("from").GetDateTimeOffset() <= time &&
                        r.GetProperty("through").GetDateTimeOffset() >= time).ToArray();
                    Require(owner == null ? matches.Length == 0 :
                        matches.Length == 1 && p.Source == QuotaSources.CodexAppServerV2 &&
                        matches[0].GetProperty("accountKeySource").GetString() == "codex_account_id" &&
                        matches[0].GetProperty("accountKey").GetString() == owner, "Unproved or missing owner.");
                }
            }

            var mixed = await Open("mixed");
            Check(await mixed.GetQuotaHistoryWithAccountsAsync(1, default));
            await Collect(mixed, Poll(a, "fixture-A", 'a', both: true));
            await Collect(mixed, Poll(b, "fixture-B", 'b'));
            var assessment = await Live(mixed);
            Require(assessment.Lead == assessment.Primary && assessment.Primary?.AccountKey == keyB &&
                assessment.Secondary?.AccountKey == keyA && assessment.Windows.All(w =>
                    !w.HasConflict && !w.IsStale && w.AccountKeySource == "codex_account_id"),
                "Expected B primary and A secondary in one live response.");
            var snapshot = await Read(mixed);
            Require(snapshot.Points.Select(p => p.SeriesKey).Distinct().Count() == 3 &&
                snapshot.Points.All(p => p.SeriesKey?.Length == 64) &&
                snapshot.Points.Single(p => p.ObservedAt == b).BreakBefore && snapshot.ResetEvents.Count == 0,
                "The same-minute account change lost a segment or created a reset.");
            Check(snapshot, (a, "primary", keyA), (a, "secondary", keyA), (b, "primary", keyB));

            // A day boundary may split two polls sharing one native millisecond. Only one
            // observation made it to the ledger, so neither page can identify its own poll.
            var cut = a.AddTicks(4000);
            Require(a.ToUnixTimeMilliseconds() == cut.ToUnixTimeMilliseconds(), "Expected a split millisecond.");
            foreach (var proofOnLeft in new[] { false, true })
            {
                var split = await Open(proofOnLeft ? "proof-left" : "proof-right");
                var left = Poll(a, "fixture-A", 'a');
                var right = Poll(cut, "fixture-B", 'b');
                await Collect(split, proofOnLeft ? left : left with { RateLimitObservations = [], RateLimitAccountLinks = [] });
                await Collect(split, proofOnLeft ? right with { RateLimitObservations = [], RateLimitAccountLinks = [] } : right);
                Check(await Read(split), (a, "primary", null), (cut, "primary", null));
                Check(await ReadAsync(split, 1, cut), (a, "primary", null));
                Check(await ReadAsync(split, 1, cut.AddDays(1)), (cut, "primary", null));
            }

            // Cutting an uncontested millisecond at either end still permits verification.
            Check(await ReadAsync(mixed, 1, cut), (a, "primary", keyA), (a, "secondary", keyA));
            Check(await ReadAsync(mixed, 1, a.AddDays(1)),
                (a, "primary", keyA), (a, "secondary", keyA), (b, "primary", keyB));
            // Only the primary has a competing official reading. A local row cannot veto the secondary.
            await Collect(mixed, Poll(cut, "fixture-B", 'b') with { RateLimitObservations = [], RateLimitAccountLinks = [] });
            await mixed.InsertQuotaSampleAsync("edge-local", "codex", "fixture", cut,
                new QuotaWindow("secondary", 18, 10080, DateTimeOffset.FromUnixTimeSeconds(reset + 86400),
                    "pro", ProvenanceGrade.OfficialLive) { Source = QuotaSources.CodexLocalJsonl, FetchedAt = cut });
            Check(await ReadAsync(mixed, 1, cut), (a, "primary", null), (a, "secondary", keyA));

            var first = start.AddSeconds(2);
            var last = first.AddTicks(9999);
            var high = Poll(first.AddMinutes(-2), "fixture-A", 'a', used: 88);
            var drop = Poll(first, "fixture-A", 'a');
            var restart = Poll(last, "fixture-B", 'b');
            static CodexRateLimitAccountLink Direct(CodexQuotaFetchResult poll) =>
                poll.RateLimitAccountLinks.Single(l => l.ScopeRef ==
                    poll.RateLimitObservations.Single(o => o.LimitId == "codex").SourceEventKey);
            Require(Direct(drop).ScopeRef == Direct(restart).ScopeRef, "The two polls must share native evidence.");

            // A's pending drop cannot supply B's owner, even if only A's link survives a revocation.
            var pending = await Open("pending");
            await Collect(pending, high);
            await Collect(pending, drop);
            await Collect(pending, restart with { RateLimitAccountLinks = [] });
            Check(await Read(pending), (high.FetchedAt, "primary", keyA), (last, "primary", null));
            Check(await ReadAsync(pending, 1, last.AddDays(1)), (last, "primary", null));
            await pending.InsertCodexRateLimitAccountLinksAsync(restart.RateLimitAccountLinks);
            Check(await ReadAsync(pending, 1, last.AddDays(1)), (last, "primary", null));
            await pending.InsertCodexRateLimitAccountLinksAsync([Revoke(Direct(restart))]);
            Check(await Read(pending), (high.FetchedAt, "primary", keyA), (last, "primary", null));

            // The same veto must survive the decision to reject A's drop, including on a warm book.
            var island = await Open("island");
            await Collect(island, high);
            await Collect(island, Poll(first, "fixture-B", null) with { RateLimitAccountLinks = [] });
            await Collect(island, Poll(last, "fixture-A", 'a'));
            Check(await Read(island), (high.FetchedAt, "primary", keyA), (first, "primary", null));
            await Collect(island, Poll(later, "fixture-A", 'a', used: 88));
            Check(await Read(island), (high.FetchedAt, "primary", keyA), (first, "primary", null), (later, "primary", keyA));
            Check(await ReadAsync(island, 1, last), (high.FetchedAt, "primary", keyA), (first, "primary", null));

            // Without account/read, one window of a pair can lose its minute key. Only the
            // surviving window belongs to that poll. Exercise both directions and a clipped pair.
            foreach (var secondary in new[] { false, true })
            {
                var collision = await Open(secondary ? "secondary" : "primary");
                var saved = Poll(first, "fixture-A", 'a', secondaryOnly: secondary);
                await Collect(collision, saved with { RateLimitObservations = [], RateLimitAccountLinks = [] });
                await Collect(collision, Poll(last, "fixture-B", null, both: true));
                var kept = secondary ? "secondary" : "primary";
                var survivor = secondary ? "primary" : "secondary";
                Check(await Read(collision), (first, kept, null), (last, survivor, keyB));
                Check(await ReadAsync(collision, 1, last), (first, kept, null));
                Check(await ReadAsync(collision, 1, last.AddDays(1)), (last, survivor, keyB));
            }

            // Distinct material or an unrelated second window cannot claim or veto this reading.
            var distinct = await Open("distinct");
            await Collect(distinct, high);
            await Collect(distinct, Poll(first, "fixture-A", 'a', used: 41) with
                { RateLimitObservations = [], RateLimitAccountLinks = [] });
            await Collect(distinct, restart);
            Check(await Read(distinct), (high.FetchedAt, "primary", keyA), (last, "primary", keyB));
            Check(await ReadAsync(distinct, 1, last.AddDays(1)), (last, "primary", keyB));
            var accepted = await Open("accepted");
            await Collect(accepted, Poll(first, "fixture-A", 'a', used: 41) with
                { RateLimitObservations = [], RateLimitAccountLinks = [] });
            await Collect(accepted, restart);
            Check(await Read(accepted), (first, "primary", null), (last, "primary", keyB));
            Check(await ReadAsync(accepted, 1, last.AddDays(1)), (last, "primary", keyB));
            var unrelated = await Open("unrelated");
            await Collect(unrelated, drop);
            await Collect(unrelated, Poll(last, "fixture-B", null, secondaryOnly: true) with
                { RateLimitObservations = [], RateLimitAccountLinks = [] });
            Check(await Read(unrelated), (first, "primary", keyA), (last, "secondary", null));
            Check(await ReadAsync(unrelated, 1, last), (first, "primary", keyA));

            // Two unscoped writes use the original bucket. A scoped duplicate can instead
            // reuse a fingerprint only at the same tick. A normal unscoped pair stays intact.
            foreach (var scoped in new[] { false, true })
            {
                var duplicate = await Open(scoped ? "same-tick" : "legacy-pair");
                var earlierPoll = Poll(first, "fixture-A", scoped ? 'a' : null);
                var when = scoped ? first : last;
                await Collect(duplicate, earlierPoll with { RateLimitObservations = [], RateLimitAccountLinks = [] });
                await Collect(duplicate, Poll(when, "fixture-B", scoped ? 'b' : null, both: true));
                Check(await Read(duplicate), (first, "primary", null), (when, "secondary", keyB));
            }
            var intact = await Open("intact");
            await Collect(intact, Poll(first, "fixture-A", null, both: true));
            Check(await Read(intact), (first, "primary", keyA), (first, "secondary", keyA));

            // A can preempt the first window without leaving a native observation. Two old B
            // observations then look exactly as if B stored it. Only a write proof distinguishes them.
            async Task Legacy(TelemetryRepository db, CodexQuotaFetchResult poll)
            {
                await Collect(db, poll with { RateLimitAccountLinks = [] });
                Require(await db.InsertCodexRateLimitAccountLinksAsync([Direct(poll)]) == 1, "Missing old poll link.");
            }
            string Request(string slot, long seconds) => EventKeyFactory.CreateCodexQuotaPoll(
                QuotaSources.CodexAppServerV2, slot, DateTimeOffset.FromUnixTimeSeconds(seconds), a);
            foreach (var primaryFirst in new[] { false, true })
            foreach (var single in new[] { false, true })
            foreach (var stamped in new[] { false, true })
            {
                var cycle = Enumerable.Range(0, 256).Select(i => reset + i).First(r =>
                    (string.CompareOrdinal(Request("primary", r), Request("secondary", r + 86400)) < 0) == primaryFirst);
                var slot = primaryFirst ? "primary" : "secondary";
                var label = $"repeat-{slot}-single-{single}-stamped-{stamped}";
                var db = await Open(label);
                var initialB = Poll(a, "fixture-B", 'b', both: !single, secondaryOnly: single && !primaryFirst, resetAt: cycle);
                if (stamped) await Collect(db, initialB);
                else
                {
                    var prior = Poll(a, "fixture-A", 'b', secondaryOnly: !primaryFirst, resetAt: cycle);
                    await Collect(db, prior with { RateLimitObservations = [], RateLimitAccountLinks = [] });
                    await Legacy(db, initialB);
                }
                if (single)
                    await db.InsertQuotaSampleAsync("other", "codex", "fixture", a.AddDays(-3),
                        new QuotaWindow("primary", 29, 300, a.AddDays(-3).AddHours(3), "pro", ProvenanceGrade.OfficialLive)
                            { Source = QuotaSources.CodexLocalJsonl, FetchedAt = a.AddDays(-3) });
                await Legacy(db, Poll(a, "fixture-B", 'b', both: true, used: single || primaryFirst ? 42 : 43,
                    secondaryUsed: single || !primaryFirst ? 18 : 19, resetAt: cycle));
                var live = (await Live(db)).Windows.Single(w => w.WindowName == slot);
                var expected = stamped ? keyB : null;
                Require(await db.CountAsync("quota_samples") == 3 && live.ObservedAt == a &&
                    live.UsedPercent == (primaryFirst ? 42 : 18) && !live.IsStale && !live.HasConflict &&
                    live.AccountKey == expected, $"Wrong retained live window in {label}.");
                foreach (var through in new[] { a.AddTicks(1), end })
                {
                    var history = await ReadAsync(db, 1, through);
                    var point = history.Points.Single(p => p.WindowName == slot && p.ObservedAt == a);
                    var run = history.AccountRuns!.SingleOrDefault(r => r.WindowName == slot && r.SeriesKey == point.SeriesKey
                        && r.From <= a && r.Through >= a);
                    Require(point.UsedPercent == live.UsedPercent && run?.AccountKey == expected, $"Wrong history in {label}.");
                }
            }

            // A repeat can mention both readings while writing only the other window. Its
            // stamp cannot substitute for the first stamp, or erase a matching one.
            var wrongOwners = new List<string>();
            async Task CheckWindow(TelemetryRepository db, string label, string slot, string? expected)
            {
                var used = slot == "primary" ? 42 : 18;
                var live = (await Live(db)).Windows.Single(w => w.WindowName == slot);
                Require(live.ObservedAt == a && live.FetchedAt == a && !live.IsStale && live.UsedPercent == used,
                    $"Changed live reading in {label}.");
                var owners = new List<string?> { live.AccountKey };
                foreach (var through in new[] { a.AddTicks(1), end })
                {
                    var history = await ReadAsync(db, 1, through); // Also checks against the full read.
                    var point = history.Points.Single(p => p.WindowName == slot && p.ObservedAt == a);
                    Require(point.UsedPercent == used, $"Changed history in {label}.");
                    owners.Add(history.AccountRuns!.SingleOrDefault(r => r.WindowName == slot && r.SeriesKey == point.SeriesKey
                        && r.From <= a && r.Through >= a)?.AccountKey);
                }
                if (owners.Any(o => o != expected) || (expected is not null && live.HasConflict))
                    wrongOwners.Add($"{label} {slot} live/left/whole matches={string.Join("/", owners.Select(o => o == expected))}");
            }

            foreach (var primaryFirst in new[] { true, false })
            foreach (var scope in new char?[] { 'b', null })
            {
                var cycle = Enumerable.Range(0, 256).Select(i => reset + i).First(r =>
                    (string.CompareOrdinal(Request("primary", r), Request("secondary", r + 86400)) < 0) == primaryFirst);
                var slot = primaryFirst ? "primary" : "secondary";
                var label = $"split-stamps-{slot}-{scope ?? '-'}";
                var db = await Open(label);
                var single = Poll(a, "fixture-B", scope, secondaryOnly: !primaryFirst, resetAt: cycle);
                var both = Poll(a, "fixture-B", scope, both: true, resetAt: cycle);
                await Collect(db, single);
                await CheckWindow(db, label + "-before", slot, keyB);
                await Collect(db, both);
                Require(await db.CountAsync("quota_samples") == 2, $"Expected exactly two writes in {label}.");
                await CheckWindow(db, label, slot, keyB);
                await CheckWindow(db, label, primaryFirst ? "secondary" : "primary", keyB);
                if (primaryFirst)
                {
                    await Collect(db, Poll(a.AddMinutes(1), "fixture-B", scope, secondaryOnly: true,
                        secondaryUsed: 19, resetAt: cycle));
                    await CheckWindow(db, label + "-later-peer", slot, keyB);
                }
                await db.InsertCodexRateLimitAccountLinksAsync([Revoke(Direct(primaryFirst ? single : both))]);
                await CheckWindow(db, label + "-revoked", slot, null);
            }

            var original = Poll(a, "fixture-B", 'b');
            var repeat = Poll(a, "fixture-B", 'b', both: true);
            // Two different readings of the peer cannot both own a single history point.
            // Each can still prove its own write beside the unchanged, stamped window.
            foreach (var keepPrimary in new[] { true, false })
            {
                var slot = keepPrimary ? "primary" : "secondary";
                var label = "changed-peer-" + slot;
                var db = await Open(label);
                await Collect(db, repeat);
                await CheckWindow(db, label + "-before", slot, keyB);
                var changed = Poll(a, "fixture-B", 'b', both: true, used: keepPrimary ? 42 : 43,
                    secondaryUsed: keepPrimary ? 19 : 18);
                await Collect(db, changed);
                Require(await db.CountAsync("quota_samples") == 3, $"Missing changed peer in {label}.");
                await CheckWindow(db, label, slot, keyB);
                await db.InsertCodexRateLimitAccountLinksAsync([Revoke(Direct(changed))]);
                await CheckWindow(db, label + "-revoked", slot, null);
            }

            var badPeer = await Open("one-unmatched-peer");
            await Collect(badPeer, original);
            await Collect(badPeer, repeat);
            await Collect(badPeer, Poll(a, "fixture-B", 'b', both: true, secondaryUsed: 19) with
                { Windows = Poll(a, "fixture-B", 'b', both: true, secondaryUsed: 20).Windows });
            await CheckWindow(badPeer, "one-unmatched-peer", "primary", null);

            var clipped = await Open("clipped-peer-competitor");
            await Collect(clipped, original);
            await Collect(clipped, repeat);
            await Collect(clipped, Poll(a.AddTicks(1), "fixture-A", 'a', secondaryOnly: true) with
                { RateLimitObservations = [], RateLimitAccountLinks = [] });
            await CheckWindow(clipped, "clipped-peer-competitor", "primary", null);

            var waiting = await Open("pending-peer");
            await Collect(waiting, Poll(a.AddMinutes(-2), "fixture-B", 'b', secondaryOnly: true, secondaryUsed: 88));
            await Collect(waiting, original);
            await CheckWindow(waiting, "before-drop", "primary", keyB);
            await Collect(waiting, repeat);
            foreach (var state in new[] { "pending", "rejected" })
            {
                if (state == "rejected")
                    await Collect(waiting, Poll(a.AddMinutes(1), "fixture-B", 'b', secondaryOnly: true, secondaryUsed: 88));
                await using var cn = new SqliteConnection($"Data Source={waiting.DatabasePath};Mode=ReadOnly;Pooling=False");
                await cn.OpenAsync();
                await using var cmd = cn.CreateCommand();
                cmd.CommandText = """
                    SELECT admission_state FROM quota_samples JOIN quota_sample_admissions USING(event_key)
                    WHERE window_name='secondary' AND used_percent=18 AND observed_at=$at;
                    """;
                cmd.Parameters.AddWithValue("$at", a.UtcDateTime.ToString("O"));
                Require(await cmd.ExecuteScalarAsync() as string == state && (await Live(waiting)).Secondary?.UsedPercent == 88
                    && !(await Read(waiting)).Points.Any(p => p.WindowName == "secondary" && p.ObservedAt == a),
                    $"Expected a hidden {state} peer.");
                await CheckWindow(waiting, state + "-peer", "primary", keyB);
            }

            async Task RejectRepeat(string label, CodexQuotaFetchResult next, bool legacy = false)
            {
                var db = await Open("bad-repeat-" + label);
                if (legacy) await Legacy(db, original);
                else await Collect(db, original);
                await Collect(db, next);
                await CheckWindow(db, label, "primary", null);
            }
            await RejectRepeat("no-original-stamp", repeat, legacy: true);
            await RejectRepeat("different-account", Poll(a, "fixture-A", 'b', both: true));
            await RejectRepeat("different-scope", Poll(a, "fixture-B", 'a', both: true));
            var otherTick = QuotaPollEvidence.Fingerprint(a.AddTicks(1), repeat.AccountScopeHash);
            await RejectRepeat("different-tick", repeat with
                { RateLimitAccountLinks = [Direct(repeat) with { EvidenceRef = QuotaPollEvidence.Reference(otherTick, 2) }] });
            await RejectRepeat("missing-link", repeat with { RateLimitAccountLinks = [] });
            await RejectRepeat("invalid-stamp", repeat with
                { RateLimitAccountLinks = [Direct(repeat) with { EvidenceRef = "poll2:2:bad" }] });
            var stamp = QuotaPollEvidence.Reference(QuotaPollEvidence.Fingerprint(a, repeat.AccountScopeHash), 2);
            var badPadding = stamp[..^3] + (char)(stamp[^3] + 1) + "==";
            await RejectRepeat("noncanonical-stamp", repeat with
                { RateLimitAccountLinks = [Direct(repeat) with { EvidenceRef = badPadding }] });
            await RejectRepeat("wrong-peer", repeat with
                { Windows = Poll(a, "fixture-B", 'b', both: true, secondaryUsed: 19).Windows });
            await RejectRepeat("different-source", repeat with { Windows = [original.Windows.Single(),
                repeat.Windows.Single(w => w.WindowName == "secondary") with { Source = QuotaSources.CodexLocalJsonl }] });
            var preempted = await Open("no-write");
            await Collect(preempted, Poll(a, "fixture-A", 'b') with { RateLimitObservations = [], RateLimitAccountLinks = [] });
            await Collect(preempted, original); // B's first link says poll2:0.
            await Collect(preempted, repeat);
            await CheckWindow(preempted, "no-write", "primary", null);

            async Task CheckSplit(TelemetryRepository db, string label, string slot, DateTimeOffset at,
                string? expectedLive, string? expectedHistory, int? historyPoints = null)
            {
                var used = slot == "primary" ? 42 : 18;
                var live = (await Live(db)).Windows.Single(w => w.WindowName == slot);
                var window = (await db.GetQuotaWindowsAsync("codex")).Single(w => w.WindowName == slot);
                Require(live.ObservedAt == at && live.FetchedAt == at && !live.IsStale && live.UsedPercent == used
                    && live.AccountKey == window.AccountKey && window.ObservedAt == at && window.UsedPercent == used
                    && live.HasConflict == window.HasConflict, $"Changed live reading in {label}.");
                var histMatches = new List<bool>();
                foreach (var through in new[] { at.AddTicks(1), end })
                {
                    var history = await ReadAsync(db, 1, through);
                    var points = history.Points.Where(p => p.WindowName == slot && p.ObservedAt == at).ToArray();
                    Require(points.Length == (historyPoints ?? 1) && points.All(p => p.UsedPercent == used),
                        $"Changed history in {label}.");
                    histMatches.Add(points.All(p => history.AccountRuns!.SingleOrDefault(r =>
                        r.WindowName == slot && r.SeriesKey == p.SeriesKey
                        && r.From <= at && r.Through >= at)?.AccountKey == expectedHistory));
                }
                if (live.AccountKey != expectedLive || live.HasConflict || histMatches.Any(m => !m))
                    wrongOwners.Add($"{label} {slot} live={live.AccountKey == expectedLive} conflict={live.HasConflict} hist={string.Join("/", histMatches)}");
            }

            // A1-A4: Live selection already pinned B's exact stamped row. A same-tick split-write repeat
            // must preserve B on live surfaces while keeping same-millisecond history ambiguous.
            {
                var a1 = await Open("a1-same-scope-41-42");
                await Collect(a1, Poll(last, "fixture-A", 'b', used: 41) with { RateLimitObservations = [], RateLimitAccountLinks = [] });
                await Collect(a1, Poll(last, "fixture-B", 'b', both: true));
                await CheckSplit(a1, "a1-first", "primary", last, keyB, null);
                await Collect(a1, Poll(last, "fixture-B", 'b', both: true, secondaryUsed: 19));
                await CheckSplit(a1, "a1-repeat", "primary", last, keyB, null);
                await Collect(a1, Poll(last, "fixture-A", 'b', both: true, secondaryUsed: 20));
                await CheckSplit(a1, "a1-a-peer", "primary", last, null, null);

                var a2 = await Open("a2-unscoped-scoped-42");
                await Collect(a2, Poll(last, "fixture-A", null) with { RateLimitObservations = [], RateLimitAccountLinks = [] });
                var a2First = Poll(last, "fixture-B", 'b');
                await Collect(a2, a2First);
                await CheckSplit(a2, "a2-first", "primary", last, keyB, null, historyPoints: 2);
                await Collect(a2, Poll(last, "fixture-B", 'b', both: true));
                await CheckSplit(a2, "a2-repeat", "primary", last, keyB, null, historyPoints: 2);
                await a2.InsertCodexRateLimitAccountLinksAsync([Revoke(Direct(a2First))]);
                await CheckSplit(a2, "a2-revoked", "primary", last, null, null, historyPoints: 2);

                var t1 = first.AddTicks(1);
                foreach (var otherScope in new[] { false, true })
                {
                    var label = otherScope ? "a4-other-scope-tick" : "a3-same-scope-tick";
                    var db = await Open(label);
                    await Collect(db, Poll(first, "fixture-A", otherScope ? 'a' : 'b') with
                        { RateLimitObservations = [], RateLimitAccountLinks = [] });
                    await Collect(db, Poll(t1, "fixture-B", 'b'));
                    await CheckSplit(db, label + "-first", "primary", t1, keyB, null);
                    await Collect(db, Poll(t1, "fixture-B", 'b', both: true));
                    await CheckSplit(db, label + "-repeat", "primary", t1, keyB, null);
                }
            }

            // B1-B3: B's own stamped single-window observation on the peer must not veto B's window,
            // while another account's or a revoked peer-only observation must still veto it.
            {
                var b1 = await Open("b1-peer-alone-secondary");
                await Collect(b1, original);
                await Collect(b1, repeat);
                await CheckSplit(b1, "b1-before", "secondary", a, keyB, keyB);
                await Collect(b1, Poll(a, "fixture-B", 'b', both: true, used: 43, secondaryUsed: 18));
                await CheckSplit(b1, "b1-after", "secondary", a, keyB, keyB);

                var b2 = await Open("b2-peer-alone-primary");
                var b2Alone = Poll(a, "fixture-B", 'b', secondaryOnly: true);
                await Collect(b2, b2Alone);
                await Collect(b2, repeat);
                await CheckSplit(b2, "b2-before", "primary", a, keyB, keyB);
                await Collect(b2, Poll(a, "fixture-B", 'b', both: true, secondaryUsed: 19));
                await CheckSplit(b2, "b2-after", "primary", a, keyB, keyB);
                await b2.InsertCodexRateLimitAccountLinksAsync([Revoke(Direct(b2Alone))]);
                await CheckSplit(b2, "b2-revoked-alone", "primary", a, null, null);

                var b3 = await Open("b3-peer-alone-pending");
                await Collect(b3, Poll(a.AddMinutes(-2), "fixture-B", 'b', secondaryOnly: true, secondaryUsed: 88));
                await Collect(b3, Poll(a, "fixture-B", 'b', secondaryOnly: true, secondaryUsed: 17));
                await Collect(b3, original);
                await CheckSplit(b3, "b3-before", "primary", a, keyB, keyB);
                await Collect(b3, repeat);
                await CheckSplit(b3, "b3-after", "primary", a, keyB, keyB);

                var c1 = await Open("c1-peer-alone-other-account");
                await Collect(c1, Poll(a.AddMinutes(-2), "fixture-B", 'b', secondaryOnly: true, secondaryUsed: 88));
                await Collect(c1, Poll(a, "fixture-A", 'b', secondaryOnly: true, secondaryUsed: 18));
                await Collect(c1, original);
                await Collect(c1, repeat);
                await CheckSplit(c1, "c1-a-pending-alone", "primary", a, null, null);
            }

            // B4-B5: Unrelated unproved peer rows (same or different plan) must not veto a stamped window.
            {
                var b4 = await Open("b4-unproved-unrelated-peer");
                await Collect(b4, Poll(a, "fixture-A", 'b', secondaryOnly: true, secondaryUsed: 17) with
                    { RateLimitObservations = [], RateLimitAccountLinks = [] });
                await Collect(b4, repeat);
                await CheckSplit(b4, "b4-before", "primary", a, keyB, keyB);
                await Collect(b4, Poll(a, "fixture-B", 'b', both: true, secondaryUsed: 19));
                await CheckSplit(b4, "b4-after", "primary", a, keyB, keyB);

                var b5 = await Open("b5-unproved-other-plan-peer");
                var rawPeer = Poll(a, "fixture-A", 'b', secondaryOnly: true, secondaryUsed: 17);
                await Collect(b5, rawPeer with
                {
                    Windows = [rawPeer.Windows.Single() with { PlanType = "plus" }],
                    RateLimitObservations = [],
                    RateLimitAccountLinks = []
                });
                await Collect(b5, original);
                await CheckSplit(b5, "b5-before", "primary", a, keyB, keyB);
                await Collect(b5, repeat);
                await CheckSplit(b5, "b5-after", "primary", a, keyB, keyB);
            }

            Require(wrongOwners.Count == 0, string.Join(", ", wrongOwners));

            var shared = await Open("shared");
            await Collect(shared, Poll(a, "fixture-A", 'a'));
            Require((await Live(shared)).Lead?.AccountKey == keyA, "First native identity missing.");
            await Collect(shared, Poll(later, "fixture-B", 'a'));
            Require((await Live(shared)).Lead?.AccountKey == keyB, "Second native identity missing.");
            var together = await Read(shared);
            Require(together.Points[0].SeriesKey != null && together.Points[0].SeriesKey == together.Points[1].SeriesKey &&
                !together.Points[1].BreakBefore, "A common admission scope should reuse its series.");
            Check(together, (a, "primary", keyA), (later, "primary", keyB));

            var late = await Open("late");
            var input = Poll(a, "fixture-A", 'a');
            await Collect(late, input with { RateLimitObservations = [], RateLimitAccountLinks = [] });
            var initial = await Read(late);
            Check(initial, (a, "primary", null));
            // The first read must not have created the optional ledger. Exercise its original TEXT layout.
            await using (var connection = new SqliteConnection($"Data Source={Path.Combine(root.FullName, "late.db")};Pooling=False"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    CREATE TABLE codex_rate_limit_observations (
                        source_event_key TEXT PRIMARY KEY, equivalence_key TEXT, source TEXT, thread_id TEXT,
                        page_id TEXT, origin_thread_id TEXT, event_ordinal INTEGER, line_number INTEGER,
                        line_offset INTEGER, collection_item TEXT, first_event_key TEXT, first_scan_file_id INTEGER,
                        observed_at TEXT, observed_at_raw TEXT, fetched_at TEXT, ingested_at TEXT, limit_id TEXT,
                        limit_name TEXT, plan_type TEXT, primary_used_percent REAL, primary_window_minutes INTEGER,
                        primary_resets_at_unix INTEGER, secondary_used_percent REAL, secondary_window_minutes INTEGER,
                        secondary_resets_at_unix INTEGER, credits_balance_text TEXT, credits_balance_e10 INTEGER,
                        credits_has_credits INTEGER, credits_unlimited INTEGER, rate_limit_reached_type TEXT,
                        spend_control_reached_json TEXT, individual_limit_json TEXT, extra_json TEXT, parse_warnings TEXT
                    ) WITHOUT ROWID;
                    """;
                await command.ExecuteNonQueryAsync();
            }
            var near = Poll(a.AddMilliseconds(1), "fixture-B", 'b');
            await late.InsertCodexRateLimitObservationsAsync(near.RateLimitObservations);
            await late.InsertCodexRateLimitAccountLinksAsync(near.RateLimitAccountLinks);
            await late.InsertCodexRateLimitObservationsAsync(input.RateLimitObservations);
            var unbound = await Read(late);
            Check(unbound, (a, "primary", null));
            Require((await Live(late)).Lead?.AccountKey == null, "Neighbor supplied an account.");
            var rows = late.QuotaBookCounts.Rows;
            await late.InsertCodexRateLimitAccountLinksAsync(input.RateLimitAccountLinks);
            Require((await Live(late)).Lead?.AccountKey == keyA, "Late native proof missed.");
            var bound = await Read(late);
            Check(bound, (a, "primary", keyA));
            var canon = input.RateLimitObservations.Single(o => o.LimitId == "codex");
            var link = input.RateLimitAccountLinks.Single(l => l.ScopeRef == canon.SourceEventKey);
            CodexRateLimitAccountLink Revoke(CodexRateLimitAccountLink current) =>
                CodexRateLimitObservationExtractor.CreateAccountLink(current.ScopeKind, current.ScopeRef, null,
                    current.AccountScopeHash, current.EvidenceType, current.EvidenceRef, current.EvidenceObservedAt,
                    now, CodexRateLimitAccountEvidence.Revokes, current.LinkKey);
            var conflict = CodexRateLimitObservationExtractor.CreateAccountLink(link.ScopeKind, link.ScopeRef, null,
                keyB, link.EvidenceType, link.EvidenceRef, link.EvidenceObservedAt, now);
            await late.InsertCodexRateLimitAccountLinksAsync([conflict]);
            Require((await Live(late)).Lead is { HasConflict: true, AccountKey: null }, "Conflict hidden.");
            Check(await Read(late), (a, "primary", null));
            await late.InsertCodexRateLimitAccountLinksAsync([Revoke(conflict)]);
            Check(await Read(late), (a, "primary", keyA));
            await late.InsertCodexRateLimitAccountLinksAsync([Revoke(link)]);
            Require((await Live(late)).Lead?.AccountKey == null, "Revocation ignored.");
            var revoked = await Read(late);
            Check(revoked, (a, "primary", null));
            Require(late.QuotaBookCounts.Rows == rows && late.QuotaBookCounts.Followed >= 4,
                "Link-only updates should not reread quota blocks.");

            var legacy = await Open("legacy");
            await Collect(legacy, Poll(a, "fixture-A", null));
            Require((await Live(legacy)).Lead?.AccountKey == keyA, "A native poll can have no V12 scope.");
            var old = await Read(legacy);
            Require(old.Points.Single() is { SeriesKey: null, Source: QuotaSources.CodexAppServerV2 },
                "A poll without admission scope was lost or relabeled.");
            Check(old, (a, "primary", keyA));
            var before = start.AddHours(-2);
            var after = before.AddMinutes(2);
            async Task Local(string name, DateTimeOffset at, int used, DateTimeOffset target) =>
                await legacy.InsertQuotaSampleAsync(name, "codex", "fixture", at,
                    new QuotaWindow("secondary", used, 300, target, "pro", ProvenanceGrade.OfficialLive)
                    { Source = QuotaSources.CodexLocalJsonl, FetchedAt = at });
            await Local("before", before, 80, before.AddMinutes(1));
            await Local("after", after, 0, before.AddMinutes(301));
            var local = await Read(legacy);
            Require(local.LocalBoundaries.Count == 1 && local.ResetEvents.Count == 0 &&
                local.Points.Count(p => p.Source == QuotaSources.CodexLocalJsonl && p.SeriesKey == null) == 2,
                "Local boundaries or supplemental source changed.");
            Check(local, (a, "primary", keyA), (before, "secondary", null), (after, "secondary", null));

            var hidden = await Open("minute");
            var earlier = start.AddMinutes(-37);
            await Collect(hidden, Poll(earlier, "fixture-A", 'a'));
            Require((await Live(hidden)).Lead is { IsStale: true, AccountKey: null },
                "The stale live window should not establish the current owner.");
            await Collect(hidden, Poll(a, "fixture-B", 'a'));
            Require((await Live(hidden)).Lead?.AccountKey == keyB, "The hidden poll did not name B.");
            await Collect(hidden, Poll(b, "fixture-A", 'a'));
            Require((await Live(hidden)).Lead?.AccountKey == keyA, "The last poll did not name A.");
            var minute = await Read(hidden);
            Require(await hidden.CountAsync("quota_samples") == 3 && minute.Points.Select(p => p.SeriesKey).Distinct().Count() == 1,
                "The minute fixture did not produce three samples in one series.");
            Check(minute, (earlier, "primary", keyA), (b, "primary", keyA));
            var runs = JsonSerializer.SerializeToElement(minute, Wire).GetProperty("accountRuns");
            Require(runs.GetArrayLength() == 2 && !runs.EnumerateArray().Any(r =>
                r.GetProperty("from").GetDateTimeOffset() <= a && r.GetProperty("through").GetDateTimeOffset() >= a),
                "An intervening B hidden by minute selection was attributed to A.");
            Check(await ReadAsync(hidden, 1, b), (earlier, "primary", keyA), (a, "primary", keyB));

            var unknown = await Open("unknown");
            await Collect(unknown, Poll(earlier, "fixture-A", 'a'));
            await Collect(unknown, Poll(a, "fixture-A", 'a') with { RateLimitAccountLinks = [] });
            await Collect(unknown, Poll(b, "fixture-A", 'a'));
            var separated = await Read(unknown);
            Check(separated, (earlier, "primary", keyA), (b, "primary", keyA));
            Require(JsonSerializer.SerializeToElement(separated, Wire).GetProperty("accountRuns").GetArrayLength() == 2,
                "An unverified poll hidden by minute selection joined two runs.");

            var competing = await Open("competing");
            var pair = Poll(a, "fixture-A", 'a', both: true);
            await Collect(competing, pair);
            var alternative = pair.RateLimitObservations.Single(o => o.LimitId == "codex") with
            {
                SourceEventKey = "different-primary", PrimaryUsedPercent = 43
            };
            await competing.InsertCodexRateLimitObservationsAsync([alternative]);
            Check(await Read(competing), (a, "primary", null), (a, "secondary", null));
            await competing.InsertCodexRateLimitAccountLinksAsync([
                CodexRateLimitObservationExtractor.CreateAccountLink(link.ScopeKind, alternative.SourceEventKey,
                    null, keyA, link.EvidenceType, link.EvidenceRef, a, now)]);
            Check(await Read(competing), (a, "primary", null), (a, "secondary", keyA));

            var invalid = await Open("invalid");
            var window = input.Windows.Single();
            var bucket = EventKeyFactory.CreateCodexQuotaPoll(window.Source, window.WindowName, window.ResetsAt, a);
            await invalid.InsertQuotaSampleAsync("other-event", "codex", null, a, window);
            await invalid.InsertCodexRateLimitObservationsAsync(input.RateLimitObservations);
            await invalid.InsertCodexRateLimitAccountLinksAsync(input.RateLimitAccountLinks);
            Check(await Read(invalid), (a, "primary", null));
            await invalid.InsertQuotaSampleAsync(bucket, "codex", null, a.AddTicks(1), window with { FetchedAt = a.AddTicks(1) });
            Check(await Read(invalid), (a.AddTicks(1), "primary", null));

            var rejected = await Open("rejected");
            for (var i = 0; i < 6; i++)
            {
                var at = start.AddMinutes(i);
                var reading = Poll(at, "fixture-A", 'a');
                var observation = reading.RateLimitObservations.Single(o => o.LimitId == "codex");
                var direct = reading.RateLimitAccountLinks.Single(l => l.ScopeRef == observation.SourceEventKey);
                var fallback = reading.RateLimitObservations.Single(o => o.LimitId != "codex") with { LimitId = "codex" };
                await Collect(rejected, i switch
                {
                    0 => reading with { RateLimitObservations = [observation with { PlanType = "pro " }] },
                    1 => reading with { RateLimitObservations = [fallback, observation with { CollectionItem = "rateLimitsByLimitId.other" }] },
                    2 => reading with { RateLimitObservations = [observation with { FetchedAt = at.AddSeconds(1) }] },
                    3 => reading with { RateLimitAccountLinks = [direct with { AccountScopeHash = "ABCDEF1234" }] },
                    4 => reading with { RateLimitAccountLinks = [direct with { EvidenceType = CodexRateLimitAccountEvidence.RolloutCreatorAccountHash }] },
                    _ => reading with { Windows = [reading.Windows.Single() with { FetchedAt = at.AddSeconds(1) }] }
                });
            }
            var unverified = await Read(rejected);
            Require(unverified.Points.Count == 6 && unverified.AccountRuns is [],
                "A mismatched observation, default item or non-native link supplied an account.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }

    internal static async Task<QuotaHistorySnapshot> ReadAsync(TelemetryRepository db, int days, DateTimeOffset end)
    {
        // The ordinary call can fill the book first. It must not expose or freeze the owner projection.
        var plain = await db.GetQuotaHistoryAsync(days, end, default);
        var original = JsonSerializer.Serialize(plain, Wire);
        Require(plain.AccountRuns is null && !original.Contains("accountRuns") && !original.Contains("beforeObservedAt"),
            "The default history contract changed.");
        var result = await db.GetQuotaHistoryWithAccountsAsync(days, end, default);
        var wire = JsonSerializer.Serialize(result, Wire);
        db.FollowQuotaHistory = false;
        var full = await db.GetQuotaHistoryWithAccountsAsync(days, end, default);
        db.FollowQuotaHistory = true;
        Require(wire == JsonSerializer.Serialize(full, Wire), "Warm and full reads differ.");
        Require(result.AccountRuns is not null && wire.Contains("\"accountRuns\":["), "Missing accountRuns.");
        var events = JsonSerializer.SerializeToNode(result.ResetEvents, Wire)!.AsArray();
        foreach (var reset in events) reset!.AsObject().Remove("beforeObservedAt");
        var legacy = result with { AccountRuns = null, ResetEvents = events.Deserialize<QuotaResetEvent[]>(Wire)! };
        Require(JsonSerializer.Serialize(legacy, Wire) == original,
            "The original points, events or envelope changed.");
        foreach (var forbidden in new[] { "fixture-A", "fixture-B", new string('a', 64), new string('b', 64),
            "accountScopeHash", "accountScopeSource", "account_read_email_v1", "materialFingerprint",
            "sourceEventKey", "sessionId", "accountId", "email", "accessToken", "organizationId", "evidenceRef" })
            Require(!wire.Contains(forbidden, StringComparison.OrdinalIgnoreCase), "History published a private field.");
        return result;
    }

    public static async Task ResetsAsync()
    {
        var root = Directory.CreateTempSubdirectory("quota-owner-resets-");
        try
        {
            var db = new TelemetryRepository(Path.Combine(root.FullName, "sampled.db"));
            await db.InitializeAsync(runAccountingQualityDiagnostic: false);
            var start = new DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.Zero);
            DateTimeOffset At(int minute) => start.AddMinutes(minute);
            var scope = new QuotaAccountScopeV12(new string('a', 64), TelemetryRepository.AccountReadEmailScopeSourceV12);
            var samples = new List<QuotaSampleEnvelopeV12>();
            var observations = new List<CodexRateLimitObservation>();
            var links = new List<CodexRateLimitAccountLink>();
            // The confirmation of the first dip is sampled out. The second dip crosses accounts at
            // the low point and the third at its confirming point. All three are original events.
            for (var i = 0; i < 2996; i++)
            {
                var at = At(i);
                var used = i is >= 11 and <= 31 or >= 100 and <= 120 or >= 200 and <= 220 ? 20 : 80;
                var id = i is >= 100 and <= 120 or 220 ? "fixture-B" : "fixture-A";
                var json = JsonSerializer.Serialize(new
                {
                    accountId = id,
                    rateLimits = new { limitId = "codex", primary = new { usedPercent = used,
                        windowDurationMins = 10080, resetsAt = start.AddDays(7).ToUnixTimeSeconds() } }
                });
                var quota = CodexAppServerQuotaClient.ParseRateLimitsResult(json, at).Windows.Single();
                var key = EventKeyFactory.CreateCodexQuotaPoll(quota.Source, quota.WindowName, quota.ResetsAt, at);
                samples.Add(TelemetryRepository.CreateQuotaEnvelopeV12(new(key, "codex", null, at, quota), scope));
                var native = CodexRateLimitObservationExtractor.ExtractFromAppServerResult(json, at, at);
                observations.AddRange(native.Observations);
                links.AddRange(native.AccountLinks);
            }
            await db.StoreQuotaSamplesV12Async(samples);
            await db.InsertCodexRateLimitObservationsAsync(observations);
            await db.InsertCodexRateLimitAccountLinksAsync(links);
            var history = await ReadAsync(db, 3, start.AddDays(3));
            Require(history.Points.Count == 1500 && history.Points.All(p => p.ObservedAt != At(31))
                && history.ResetEvents.Select(r => r.ObservedAt).SequenceEqual([At(11), At(100), At(200)]),
                "Expected the original three events and an omitted confirmation.");
            var body = JsonSerializer.SerializeToElement(history, Wire);
            Require(body.GetProperty("resetEvents").EnumerateArray()
                .Select(r => r.TryGetProperty("beforeObservedAt", out var before) ? before.GetDateTimeOffset() : (DateTimeOffset?)null)
                .SequenceEqual([At(10), At(99), At(199)]), "Expected each original reset's last reading before sampling.");
            var runs = body.GetProperty("accountRuns").EnumerateArray().ToArray();
            Require(runs.SelectMany(r => r.GetProperty("resetTimes").EnumerateArray())
                .Select(t => t.GetDateTimeOffset()).SequenceEqual([At(11)]),
                "A reset borrowed its predecessor or confirmation from another account.");
            Require(runs[0].GetProperty("from").GetDateTimeOffset() == At(0)
                && runs[0].GetProperty("through").GetDateTimeOffset() == At(99)
                && runs[0].GetProperty("resetTimes").GetArrayLength() == 1,
                "The first run did not retain its full unsampled evidence.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }
}
