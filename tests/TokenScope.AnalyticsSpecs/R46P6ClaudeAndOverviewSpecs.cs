using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Analytics;
using TokenScope.Core.ClaudeCode;
using TokenScope.Core.Domain;
using TokenScope.Core.Monitoring;

public static class R46P6ClaudeAndOverviewSpecs
{
    public static async Task ClaudeScanPassesConsolidatesConnectionsAndPreservesIsolationAsync()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "tokenscope-r46-p6-claude-passes",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var dbPath = Path.Combine(root, "claude-synth.db");

        try
        {
            var store = new ClaudeCodeStore(dbPath);
            await store.InitializeAsync();
            var metrics = new RuntimeOperationMetrics();

            using (var passes = new ClaudeScanPasses(store.DatabasePath, metrics))
            {
                SqliteConnection? attrDb = null;
                SqliteConnection? assignDb = null;
                SqliteConnection? desktopDb = null;
                SqliteConnection? rootsDb = null;

                var distinct = new HashSet<SqliteConnection>(ReferenceEqualityComparer.Instance);

                // 1) Initial run of all 4 passes: verify connection count converges from 4 to 2
                //    (1 shared write connection for Attribution/Assign/Desktop + 1 read connection for Roots).
                var (_, attrHit0) = await passes.Attribution.RunAsync(
                    static _ => true,
                    (db, _) =>
                    {
                        attrDb = db;
                        distinct.Add(db);
                        return Task.FromResult(("sig-1", new ClaudeAttributionRefreshResult(0, 0, false), false));
                    },
                    default);
                var (_, assignHit0) = await passes.Assign.RunAsync(
                    static _ => true,
                    (db, _) =>
                    {
                        assignDb = db;
                        distinct.Add(db);
                        return Task.FromResult(new[] { "/synth/root-a" });
                    },
                    default);
                var (_, desktopHit0) = await passes.Desktop.RunAsync(
                    static _ => true,
                    (db, _) =>
                    {
                        desktopDb = db;
                        distinct.Add(db);
                        return Task.FromResult(0);
                    },
                    default);
                var (_, rootsHit0) = await passes.Roots.RunAsync(
                    static _ => true,
                    (db, _) =>
                    {
                        rootsDb = db;
                        distinct.Add(db);
                        return Task.FromResult<(IReadOnlyList<ClaudeRootStoreStats>, IReadOnlyList<ClaudeInstanceMapping>)>(
                            (Array.Empty<ClaudeRootStoreStats>(), Array.Empty<ClaudeInstanceMapping>()));
                    },
                    default);

                Console.WriteLine(
                    $"  [R46-P6 Test2] ClaudeScanPasses distinct open connections={distinct.Count} "
                    + $"(attr==assign:{ReferenceEquals(attrDb, assignDb)}, assign==desktop:{ReferenceEquals(assignDb, desktopDb)}, attr!=roots:{!ReferenceEquals(attrDb, rootsDb)})");

                Expect(!attrHit0 && !assignHit0 && !desktopHit0 && !rootsHit0, "Initial pass invocations should all miss.");
                Expect(
                    distinct.Count == 2
                    && ReferenceEquals(attrDb, assignDb)
                    && ReferenceEquals(assignDb, desktopDb)
                    && !ReferenceEquals(attrDb, rootsDb),
                    $"Expected 2 consolidated connections (1 shared write + 1 read), observed {distinct.Count}.");

                // Verify PRAGMA alignment on the consolidated write connection (aligned with P3):
                // busy_timeout=5000, synchronous=FULL(2), wal_autocheckpoint=8192, mmap_size>0.
                long writeSync = 0, writeAutocheckpoint = 0, writeBusyTimeout = 0, writeMmap = 0, readMmap = 0;
                await passes.Assign.RunAsync(
                    static _ => false,
                    async (db, tx) =>
                    {
                        writeSync = await ReadPragmaInt64Async(db, tx, "PRAGMA synchronous;");
                        writeAutocheckpoint = await ReadPragmaInt64Async(db, tx, "PRAGMA wal_autocheckpoint;");
                        writeBusyTimeout = await ReadPragmaInt64Async(db, tx, "PRAGMA busy_timeout;");
                        writeMmap = await ReadPragmaInt64Async(db, tx, "PRAGMA mmap_size;");
                        return new[] { "/synth/root-a" };
                    },
                    default);
                await passes.Roots.RunAsync(
                    static _ => false,
                    async (db, tx) =>
                    {
                        readMmap = await ReadPragmaInt64Async(db, tx, "PRAGMA mmap_size;");
                        return (Array.Empty<ClaudeRootStoreStats>(), Array.Empty<ClaudeInstanceMapping>());
                    },
                    default);
                Expect(
                    writeSync == 2 && writeAutocheckpoint == 8192 && writeBusyTimeout == 5000 && writeMmap > 0 && readMmap > 0,
                    $"Unexpected PRAGMA values on consolidated connections: sync={writeSync}, wal_autocheckpoint={writeAutocheckpoint}, busy_timeout={writeBusyTimeout}, write_mmap={writeMmap}, read_mmap={readMmap}.");

                // 2) Second run with no DB changes -> all 4 passes must hit independently.
                Expect((await passes.Attribution.RunAsync(static _ => true, (_, _) => throw new InvalidOperationException("Attribution should have hit."), default)).Hit, "Attribution did not hit.");
                Expect((await passes.Assign.RunAsync(static _ => true, (_, _) => throw new InvalidOperationException("Assign should have hit."), default)).Hit, "Assign did not hit.");
                Expect((await passes.Desktop.RunAsync(static _ => true, (_, _) => throw new InvalidOperationException("Desktop should have hit."), default)).Hit, "Desktop did not hit.");
                Expect((await passes.Roots.RunAsync(static _ => true, (_, _) => throw new InvalidOperationException("Roots should have hit."), default)).Hit, "Roots did not hit.");

                // 3) Assign performs an actual write on the shared write connection:
                //    - Assign's next call must HIT (own write)
                //    - Attribution, Desktop, and Roots must MISS (must observe sibling's committed write!)
                var (_, assignWriteHit) = await passes.Assign.RunAsync(
                    static _ => false,
                    async (db, tx) =>
                    {
                        await ExecuteMetaUpsertAsync(db, tx, "p6_synth_assign", "v1");
                        return new[] { "/synth/root-a" };
                    },
                    default);
                Expect(!assignWriteHit, "Forced Assign write pass should report miss.");

                var (_, assignAfterOwnWriteHit) = await passes.Assign.RunAsync(
                    static _ => true,
                    (_, _) => throw new InvalidOperationException("Assign should hit after its own write."),
                    default);
                Expect(assignAfterOwnWriteHit, "Assign should hit on its own write when no peer wrote.");

                var attrSawAssign = false;
                var (_, attrAfterAssignHit) = await passes.Attribution.RunAsync(
                    static _ => true,
                    async (db, tx) =>
                    {
                        attrSawAssign = await ReadMetaAsync(db, tx, "p6_synth_assign") == "v1";
                        return ("sig-1", new ClaudeAttributionRefreshResult(0, 0, false), false);
                    },
                    default);
                Expect(!attrAfterAssignHit && attrSawAssign, "Attribution missed a write committed by sibling Assign on the shared write connection.");

                var desktopSawAssign = false;
                var (_, desktopAfterAssignHit) = await passes.Desktop.RunAsync(
                    static _ => true,
                    async (db, tx) =>
                    {
                        desktopSawAssign = await ReadMetaAsync(db, tx, "p6_synth_assign") == "v1";
                        return 1;
                    },
                    default);
                Expect(!desktopAfterAssignHit && desktopSawAssign, "Desktop missed a write committed by sibling Assign on the shared write connection.");

                var rootsSawAssign = false;
                var (_, rootsAfterAssignHit) = await passes.Roots.RunAsync(
                    static _ => true,
                    async (db, tx) =>
                    {
                        rootsSawAssign = await ReadMetaAsync(db, tx, "p6_synth_assign") == "v1";
                        return (Array.Empty<ClaudeRootStoreStats>(), Array.Empty<ClaudeInstanceMapping>());
                    },
                    default);
                Expect(!rootsAfterAssignHit && rootsSawAssign, "Roots read connection missed Assign's committed write.");

                // 4) No-op write pass (0 DB modifications) must NOT invalidate sibling passes.
                var (_, desktopNoOpHit) = await passes.Desktop.RunAsync(
                    static _ => false,
                    async (db, tx) =>
                    {
                        using var cmd = db.CreateCommand();
                        cmd.Transaction = tx;
                        cmd.CommandText = "SELECT COUNT(*) FROM cc_meta;";
                        _ = await cmd.ExecuteScalarAsync();
                        return 0;
                    },
                    default);
                Expect(!desktopNoOpHit, "Forced Desktop no-op run should miss.");
                Expect(
                    (await passes.Attribution.RunAsync(static _ => true, (_, _) => throw new InvalidOperationException("No-op Desktop invalidated Attribution."), default)).Hit
                    && (await passes.Assign.RunAsync(static _ => true, (_, _) => throw new InvalidOperationException("No-op Desktop invalidated Assign."), default)).Hit,
                    "A zero-write pass spuriously invalidated sibling passes on the shared write connection.");

                // 5) External connection write must invalidate ALL 4 passes.
                await WriteExternalMetaAsync(store.DatabasePath, "p6_synth_external", "ext1");
                Expect(!(await passes.Attribution.RunAsync(static _ => true, (_, _) => Task.FromResult(("sig-1", new ClaudeAttributionRefreshResult(0, 0, false), false)), default)).Hit, "Attribution missed external write.");
                Expect(!(await passes.Assign.RunAsync(static _ => true, (_, _) => Task.FromResult(new[] { "/synth/root-a" }), default)).Hit, "Assign missed external write.");
                Expect(!(await passes.Desktop.RunAsync(static _ => true, (_, _) => Task.FromResult(0), default)).Hit, "Desktop missed external write.");
                Expect(!(await passes.Roots.RunAsync(static _ => true, (_, _) => Task.FromResult<(IReadOnlyList<ClaudeRootStoreStats>, IReadOnlyList<ClaudeInstanceMapping>)>((Array.Empty<ClaudeRootStoreStats>(), Array.Empty<ClaudeInstanceMapping>())), default)).Hit, "Roots missed external write.");

                // 6) Failure in one pass rolls back its uncommitted write, resets the shared write
                //    connection with a new epoch, invalidates sibling passes even WITHOUT an external
                //    write (same main.data_version), and restores FULL durability PRAGMAs on reopen.
                await using var dataVersionObserver = new SqliteConnection(new SqliteConnectionStringBuilder
                {
                    DataSource = store.DatabasePath,
                    Mode = SqliteOpenMode.ReadWrite,
                    Pooling = false
                }.ToString());
                await dataVersionObserver.OpenAsync();
                var dataVersionBeforeFault = await ReadDataVersionAsync(dataVersionObserver);
                var writeConnBeforeFault = assignDb;
                var threw = false;
                try
                {
                    await passes.Assign.RunAsync(
                        static _ => false,
                        async (db, tx) =>
                        {
                            await ExecuteMetaUpsertAsync(db, tx, "p6_rolled_back_key", "must_not_persist");
                            throw new InvalidOperationException("synthetic pass failure");
                        },
                        default);
                }
                catch (InvalidOperationException)
                {
                    threw = true;
                }
                Expect(threw, "Expected synthetic exception to propagate.");
                var dataVersionAfterFault = await ReadDataVersionAsync(dataVersionObserver);

                // No external write before checking Attribution: invalidation must come purely from
                // the shared write connection epoch bump, the rolled-back key must be absent, and
                // the reopened connection must be a distinct SqliteConnection with synchronous=FULL.
                SqliteConnection? reopenedAttr = null;
                SqliteConnection? reopenedAssign = null;
                string? rolledBackValue = "sentinel";
                long reopenedSync = 0, reopenedAutocheckpoint = 0, reopenedBusyTimeout = 0;
                var (_, attrAfterResetHit) = await passes.Attribution.RunAsync(
                    static _ => true,
                    async (db, tx) =>
                    {
                        reopenedAttr = db;
                        rolledBackValue = await ReadMetaAsync(db, tx, "p6_rolled_back_key");
                        reopenedSync = await ReadPragmaInt64Async(db, tx, "PRAGMA synchronous;");
                        reopenedAutocheckpoint = await ReadPragmaInt64Async(db, tx, "PRAGMA wal_autocheckpoint;");
                        reopenedBusyTimeout = await ReadPragmaInt64Async(db, tx, "PRAGMA busy_timeout;");
                        return ("sig-1", new ClaudeAttributionRefreshResult(0, 0, false), false);
                    },
                    default);
                var (_, assignAfterResetHit) = await passes.Assign.RunAsync(
                    static _ => true,
                    (db, _) =>
                    {
                        reopenedAssign = db;
                        return Task.FromResult(new[] { "/synth/root-a" });
                    },
                    default);
                Expect(
                    !attrAfterResetHit && !assignAfterResetHit
                    && rolledBackValue is null
                    && dataVersionBeforeFault == dataVersionAfterFault
                    && reopenedAttr is not null
                    && !ReferenceEquals(reopenedAttr, writeConnBeforeFault)
                    && ReferenceEquals(reopenedAttr, reopenedAssign)
                    && reopenedSync == 2 && reopenedAutocheckpoint == 8192 && reopenedBusyTimeout == 5000,
                    "After a pass fault, epoch invalidation, rollback, data_version stability, connection replacement, or FULL PRAGMAs failed.");

                // 7) Concurrency stress across all 4 passes + external writer: zero races / lock errors
                //    and forced-written keys are actually observable by sibling/read passes.
                var tasks = new List<Task>();
                for (var worker = 0; worker < 6; worker++)
                {
                    var workerId = worker;
                    tasks.Add(Task.Run(async () =>
                    {
                        for (var iter = 0; iter < 8; iter++)
                        {
                            var key = $"p6_conc_{workerId}_{iter}";
                            var expectedVal = $"ok_{workerId}_{iter}";
                            var (_, assignConcHit) = await passes.Assign.RunAsync(
                                _ => false,
                                async (db, tx) =>
                                {
                                    await ExecuteMetaUpsertAsync(db, tx, key, expectedVal);
                                    return new[] { "/synth/root-a" };
                                },
                                default);
                            Expect(!assignConcHit, "Forced concurrent Assign write unexpectedly hit cache.");
                            string? attrVal = null;
                            await passes.Attribution.RunAsync(
                                static _ => false,
                                async (db, tx) =>
                                {
                                    attrVal = await ReadMetaAsync(db, tx, key);
                                    return ("sig-1", new ClaudeAttributionRefreshResult(0, 0, false), false);
                                },
                                default);
                            Expect(attrVal == expectedVal, $"Attribution read wrong value for {key}: {attrVal ?? "<null>"}.");
                            string? desktopVal = null;
                            await passes.Desktop.RunAsync(
                                static _ => false,
                                async (db, tx) =>
                                {
                                    desktopVal = await ReadMetaAsync(db, tx, key);
                                    return iter;
                                },
                                default);
                            Expect(desktopVal == expectedVal, $"Desktop read wrong value for {key}: {desktopVal ?? "<null>"}.");
                            string? rootsVal = null;
                            await passes.Roots.RunAsync(
                                static _ => false,
                                async (db, tx) =>
                                {
                                    rootsVal = await ReadMetaAsync(db, tx, key);
                                    return (Array.Empty<ClaudeRootStoreStats>(), Array.Empty<ClaudeInstanceMapping>());
                                },
                                default);
                            Expect(rootsVal == expectedVal, $"Roots read wrong value for {key}: {rootsVal ?? "<null>"}.");
                        }
                    }));
                }

                tasks.Add(Task.Run(async () =>
                {
                    for (var iter = 0; iter < 6; iter++)
                    {
                        await WriteExternalMetaAsync(store.DatabasePath, $"p6_ext_conc_{iter}", "ext");
                    }
                }));

                await Task.WhenAll(tasks);
            }

            // 8) Independent _stamp (overviewLedger: true) skip/trigger semantics remain intact.
            using (var overviewPass = new ClaudeDatabasePass<long>(
                       store.DatabasePath,
                       writable: false,
                       "claude.test.overview.stamp",
                       metrics,
                       overviewLedger: true))
            {
                var (count0, hit0) = await overviewPass.RunAsync(
                    static _ => true,
                    async (db, tx) => await CountMessagesAsync(db, tx),
                    default);
                Expect(!hit0 && count0 == 0, "Initial overviewLedger pass should miss with 0 messages.");

                // Unrelated cc_meta write changes data_version, NOT ClaudeLedgerStamp -> MUST HIT!
                await WriteExternalMetaAsync(store.DatabasePath, "p6_unrelated_stamp", "u1");
                var (count1, hit1) = await overviewPass.RunAsync(
                    static _ => true,
                    (_, _) => throw new InvalidOperationException("Unrelated write should not invalidate overviewLedger stamp."),
                    default);
                Expect(hit1 && count1 == 0, "overviewLedger _stamp failed to skip on unrelated table write.");

                // Writing cc_messages changes ClaudeLedgerStamp -> MUST MISS!
                await InsertSyntheticMessageAsync(store.DatabasePath, "p6-synth-msg-1", "2026-12-20T01:00:00.0000000Z");
                var (count2, hit2) = await overviewPass.RunAsync(
                    static _ => true,
                    async (db, tx) => await CountMessagesAsync(db, tx),
                    default);
                Expect(!hit2 && count2 == 1, "overviewLedger _stamp failed to refresh after cc_messages insert.");
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    public static Task OverviewUsageEliminatesDualRetentionWithExactEquivalenceAsync()
    {
        var anchorTime = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
        var rowsField = typeof(OverviewUsage).GetField("_rows", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var daysField = typeof(OverviewUsage).GetField("_days", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var anchorsField = typeof(OverviewUsage).GetField("_anchors", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var turnsField = typeof(OverviewUsage).GetField("_turns", BindingFlags.Instance | BindingFlags.NonPublic)!;

        // 1) _days-backed OverviewUsage (built via None().Replace(...)):
        //    Reading .Rows and .Anchors must return exact results WITHOUT pinning _rows/_anchors alongside _days/_turns.
        var bySession = new Dictionary<string, List<OverviewNativeRow>>(StringComparer.Ordinal);
        var turnsBySession = new Dictionary<string, Dictionary<string, OverviewAnchor>>(StringComparer.Ordinal);
        decimal expectedSum = 0;
        var expectedRowCount = 0;
        for (var s = 0; s < 20; s++)
        {
            var sid = $"synth-s-{s:D3}";
            var list = new List<OverviewNativeRow>(100);
            var turnMap = new Dictionary<string, OverviewAnchor>(StringComparer.Ordinal);
            for (var r = 0; r < 100; r++)
            {
                var at = anchorTime.AddDays(-(r % 10)).AddMinutes(r * 3 + s);
                var tokens = 100m + s * 7 + r;
                var model = at >= anchorTime.AddHours(-48) ? (r % 2 == 0 ? "gpt-6.3-astra" : "gpt-6.2-sol") : null;
                list.Add(new OverviewNativeRow(at, model, tokens, sid));
                expectedSum += tokens;
                expectedRowCount++;
                if (r % 10 == 0)
                {
                    turnMap[$"turn-{r}"] = new OverviewAnchor(at, tokens);
                }
            }
            bySession[sid] = list;
            turnsBySession[sid] = turnMap;
        }

        var daysPrimary = OverviewUsage.None(anchorTime.AddHours(-48))
            .Replace(bySession, turnsBySession, anchorTime.AddHours(-48));

        var (readCount, readSum, readAnchors, flatRowsRef, flatAnchorsRef) = ReadRowsAndAnchorsWithoutKeepingStrongRef(daysPrimary);
        Expect(
            readCount == expectedRowCount && readSum == expectedSum && readAnchors == 200,
            $"_days-backed OverviewUsage read mismatch: count={readCount}/{expectedRowCount}, sum={readSum}/{expectedSum}, anchors={readAnchors}/200.");
        Expect(
            daysField.GetValue(daysPrimary) is not null
            && rowsField.GetValue(daysPrimary) is null
            && turnsField.GetValue(daysPrimary) is not null
            && anchorsField.GetValue(daysPrimary) is null,
            "OverviewUsage retained flat _rows or _anchors alongside _days/_turns after reading .Rows/.Anchors.");

        ForceFullGc();
        Expect(
            !flatRowsRef.TryGetTarget(out _) && !flatAnchorsRef.TryGetTarget(out _),
            "Materialized flat array/dictionary from _days-backed OverviewUsage remained strongly referenced.");
        GC.KeepAlive(daysPrimary);

        // 2) Array-backed OverviewUsage (built via new OverviewUsage(rows, anchors)):
        //    Once Days() and Turns are materialized, _rows and _anchors must be released for GC.
        var (arrayPrimary, origRowsRef, origAnchorsRef) = CreateArrayBackedUsage(anchorTime, 20_000);
        var builtDays = arrayPrimary.Days();
        var builtTurns = arrayPrimary.Turns;
        Expect(builtDays.ToArray().Length == 20_000 && builtTurns.Count == 40, "Array-backed Days/Turns mismatch.");
        Expect(
            daysField.GetValue(arrayPrimary) is not null
            && rowsField.GetValue(arrayPrimary) is null
            && turnsField.GetValue(arrayPrimary) is not null
            && anchorsField.GetValue(arrayPrimary) is null,
            "Array-backed OverviewUsage still dual-retained _rows or _anchors after Days()/Turns materialized.");

        ForceFullGc();
        Expect(
            !origRowsRef.TryGetTarget(out _) && !origAnchorsRef.TryGetTarget(out _),
            "Original flat _rows array or _anchors dictionary was not collectable after Days()/Turns materialized.");
        GC.KeepAlive(arrayPrimary);

        // Reading .Rows / .Anchors after GC must still return every row and anchor accurately without re-pinning.
        var reconstructedRows = arrayPrimary.Rows;
        var reconstructedAnchors = arrayPrimary.Anchors;
        Expect(
            reconstructedRows.Length == 20_000
            && reconstructedAnchors.Count == 40
            && rowsField.GetValue(arrayPrimary) is null
            && anchorsField.GetValue(arrayPrimary) is null,
            "Post-GC .Rows/.Anchors read either lost data or re-pinned flat caches.");

        // 3) Full numerical equivalence across incremental array follow (even across GC),
        //    Replace (including aging models), ChangedSince, Between, Of, LastBefore, and OverviewProjection.
        var baseRows = Enumerable.Range(0, 20_000)
            .Select(n => new OverviewNativeRow(anchorTime.AddMinutes(-20_000 + n), n > 17_500 ? "gpt-6.3-astra" : null, 10 + n % 97, "s" + (n % 40)))
            .ToList();
        var firstLedger = new OverviewLedger([.. baseRows], []);
        var firstDays = firstLedger.Usage.Days();
        ForceFullGc(); // Ensure previous._rows is truly gone before incremental follow!

        baseRows[19_000] = baseRows[19_000] with { Tokens = 777 };
        baseRows.RemoveAt(18_500);
        baseRows.Add(new OverviewNativeRow(anchorTime.AddSeconds(-10), "gpt-6.2-sol", 555, "s1"));
        var secondLedger = new OverviewLedger([.. baseRows], []);

        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        var followedDays = secondLedger.Usage.Days(firstLedger.Usage);
        var allocBytes = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        var referenceDays = new OverviewLedger([.. baseRows], []).Usage.Days();

        Console.WriteLine(
            $"  [R46-P6 Test3] OverviewUsage dual-retention=0, post-GC 20k incremental follow alloc={allocBytes:N0} bytes");

        Expect(
            allocBytes < 1_500_000,
            $"Incremental array follow after dropping _rows allocated too much: {allocBytes:N0} bytes.");

        foreach (var (from, to) in new (DateTimeOffset?, DateTimeOffset)[]
                 {
                     (null, anchorTime),
                     (anchorTime.AddDays(-20), anchorTime),
                     (anchorTime.AddHours(-48), anchorTime),
                     (anchorTime.AddHours(-12), anchorTime.AddHours(-3)),
                     (anchorTime.AddMinutes(-999), anchorTime)
                 })
        {
            var r1 = new HashSet<string>();
            var r2 = new HashSet<string>();
            var t1 = followedDays.Between(from, to);
            var t2 = referenceDays.Between(from, to);
            Expect(
                t1.Native.Value(true, r1) == t2.Native.Value(true, r2)
                && t1.Estimated.Value(true, r1) == t2.Estimated.Value(true, r2),
                $"Between({from}, {to}) totals diverged.");
        }

        Expect(
            followedDays.LastBefore(anchorTime) == referenceDays.LastBefore(anchorTime)
            && followedDays.Of("s1").SequenceEqual(referenceDays.Of("s1"))
            && firstDays.ToArray().Length == 20_000
            && followedDays.ToArray().Length == baseRows.Count,
            "OverviewDays read paths diverged from reference.");

        // Verify duplicate identical object references, re-read value-equal objects, and session removal.
        var dupRow = baseRows[5];
        var doubled = new OverviewLedger([.. baseRows, dupRow, dupRow], []);
        var doubledDays = doubled.Usage.Days(secondLedger.Usage);
        var single = new OverviewLedger([.. baseRows, dupRow], []);
        var singleDays = single.Usage.Days(doubled.Usage);
        Expect(
            doubledDays.ToArray().Length == baseRows.Count + 2
            && singleDays.ToArray().Length == baseRows.Count + 1,
            "Duplicate row reference diffing diverged.");

        var withoutS0 = baseRows.Where(static r => r.Session != "s0").ToArray();
        var droppedS0 = new OverviewLedger(withoutS0, []);
        var droppedDays = droppedS0.Usage.Days(secondLedger.Usage);
        Expect(
            !droppedDays.Has("s0") && droppedDays.ToArray().Length == withoutS0.Length,
            "Session removal diffing failed to remove session s0.");

        // Verify OverviewUsageProjector / OverviewProjection full JSON parity AND
        // independent direct row-by-row summation across UTC and America/New_York DST boundaries.
        var query = new OverviewQuery("bootstrap", TimeZoneInfo.Utc);
        var t3 = new OverviewT3([], true);
        var quota = new OverviewQuota([], []);
        var proj = new OverviewProjection();
        _ = proj.Build(query, anchorTime, firstLedger with { Complete = true }, OverviewLedger.Missing, t3, quota);
        var incrementalView = proj.Build(query, anchorTime, secondLedger with { Complete = true }, OverviewLedger.Missing, t3, quota);
        var freshView = OverviewUsageProjector.Build(query, anchorTime, new OverviewLedger([.. baseRows], [], true), OverviewLedger.Missing, t3, quota);
        Expect(
            JsonSerializer.Serialize(incrementalView) == JsonSerializer.Serialize(freshView),
            "Incremental OverviewProjection output differed from fresh from-scratch OverviewUsageProjector.Build.");
        foreach (var period in incrementalView.Openai.Usage)
        {
            var directExact = baseRows
                .Where(r => !r.Estimated && !(r.At < period.From) && r.At < period.To)
                .Sum(static r => r.Tokens);
            Expect(
                period.Exact == (long)directExact,
                $"Direct row-by-row sum mismatch for UTC period {period.Period}: got {period.Exact}, expected {directExact}.");
        }

        // Cross-midnight & DST fallback boundary check (America/New_York, 2026-11-01 DST fallback).
        var nyZone = AnalyticsCalendar.Resolve("America/New_York");
        var fallbackDayStart = AnalyticsCalendar.Midnight(new DateTime(2026, 11, 1), nyZone);
        var fallbackDayEnd = AnalyticsCalendar.End(fallbackDayStart, nyZone, "day");
        Expect(
            fallbackDayStart == new DateTimeOffset(2026, 11, 1, 4, 0, 0, TimeSpan.Zero)
            && fallbackDayEnd == new DateTimeOffset(2026, 11, 2, 5, 0, 0, TimeSpan.Zero),
            $"America/New_York fallback day UTC boundaries were incorrect: {fallbackDayStart:O}..{fallbackDayEnd:O}.");
        var dstAnchor = new DateTimeOffset(2026, 11, 3, 14, 30, 0, TimeSpan.Zero);
        var dstRows = new[]
        {
            new OverviewNativeRow(new DateTimeOffset(2026, 11, 1, 3, 30, 0, TimeSpan.Zero), "gpt-6.3-astra", 111m, "dst-a"),
            new OverviewNativeRow(new DateTimeOffset(2026, 11, 1, 4, 30, 0, TimeSpan.Zero), "gpt-6.3-astra", 222m, "dst-a"),
            new OverviewNativeRow(new DateTimeOffset(2026, 11, 1, 5, 30, 0, TimeSpan.Zero), "gpt-6.3-astra", 333m, "dst-b"),
            new OverviewNativeRow(new DateTimeOffset(2026, 11, 2, 4, 45, 0, TimeSpan.Zero), "gpt-6.3-astra", 444m, "dst-b"),
            new OverviewNativeRow(new DateTimeOffset(2026, 11, 3, 4, 15, 0, TimeSpan.Zero), "gpt-6.3-astra", 555m, "dst-a")
        };
        var dstLedger = new OverviewLedger(dstRows, [], true);
        var nyQuery = new OverviewQuery("bootstrap", nyZone);
        var nyPanel = OverviewUsageProjector.Build(nyQuery, dstAnchor, dstLedger, OverviewLedger.Missing, t3, quota).Openai;
        foreach (var period in nyPanel.Usage)
        {
            var directExact = dstRows
                .Where(r => !r.Estimated && !(r.At < period.From) && r.At < period.To)
                .Sum(static r => r.Tokens);
            Expect(
                period.Exact == (long)directExact,
                $"America/New_York DST direct sum mismatch for {period.Period}: got {period.Exact}, expected {directExact}.");
        }

        // Concurrent first-time Days()/Turns publication on a fresh array-backed OverviewUsage:
        // all concurrent readers must observe the exact same published canonical instances with zero dual retention.
        var (concurrentUsage, _, _) = CreateArrayBackedUsage(anchorTime, 4_000);
        var observedDays = new OverviewDays<OverviewNativeRow>[8];
        var observedTurns = new System.Collections.Immutable.ImmutableDictionary<string, Dictionary<string, OverviewAnchor>>[8];
        Parallel.For(0, 8, i =>
        {
            observedDays[i] = concurrentUsage.Days();
            observedTurns[i] = concurrentUsage.Turns;
            _ = concurrentUsage.Rows.Length;
            _ = concurrentUsage.Anchors.Count;
        });
        Expect(
            observedDays.All(d => ReferenceEquals(d, observedDays[0]))
            && observedTurns.All(t => ReferenceEquals(t, observedTurns[0]))
            && rowsField.GetValue(concurrentUsage) is null
            && anchorsField.GetValue(concurrentUsage) is null,
            "Concurrent first-time Days()/Turns publication diverged or retained flat fields.");

        // Verify Replace aging & ChangedSince still work identically.
        var aged = daysPrimary.Replace(
            new Dictionary<string, List<OverviewNativeRow>>(StringComparer.Ordinal)
            {
                ["synth-s-000"] = [new OverviewNativeRow(anchorTime.AddMinutes(-5), "gpt-6.3-astra", 999m, "synth-s-000")]
            },
            new Dictionary<string, Dictionary<string, OverviewAnchor>>(StringComparer.Ordinal),
            anchorTime.AddHours(-24));
        var changed = aged.ChangedSince(daysPrimary);
        Expect(
            changed is not null && changed.Contains("synth-s-000")
            && rowsField.GetValue(aged) is null
            && anchorsField.GetValue(aged) is null,
            "Replace/ChangedSince broke or re-introduced flat retention.");

        return Task.CompletedTask;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (int Count, decimal Sum, int Anchors, WeakReference<OverviewNativeRow[]> RowsRef, WeakReference<Dictionary<(string, string), OverviewAnchor>> AnchorsRef)
        ReadRowsAndAnchorsWithoutKeepingStrongRef(OverviewUsage usage)
    {
        var rows = usage.Rows;
        var anchors = usage.Anchors;
        decimal sum = 0;
        foreach (var row in rows) sum += row.Tokens;
        return (rows.Length, sum, anchors.Count, new WeakReference<OverviewNativeRow[]>(rows), new WeakReference<Dictionary<(string, string), OverviewAnchor>>(anchors));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (OverviewUsage Usage, WeakReference<OverviewNativeRow[]> RowsRef, WeakReference<Dictionary<(string, string), OverviewAnchor>> AnchorsRef)
        CreateArrayBackedUsage(DateTimeOffset anchorTime, int count)
    {
        var rows = new OverviewNativeRow[count];
        var anchors = new Dictionary<(string Session, string Turn), OverviewAnchor>(40);
        for (var i = 0; i < count; i++)
        {
            var sid = "s" + (i % 40);
            var at = anchorTime.AddMinutes(-count + i);
            rows[i] = new OverviewNativeRow(at, null, 10 + i % 50, sid);
            if (i < 40)
            {
                anchors[(sid, "t0")] = new OverviewAnchor(at, 100 + i);
            }
        }
        return (
            new OverviewUsage(rows, anchors),
            new WeakReference<OverviewNativeRow[]>(rows),
            new WeakReference<Dictionary<(string, string), OverviewAnchor>>(anchors));
    }

    private static void ForceFullGc()
    {
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
    }

    private static async Task ExecuteMetaUpsertAsync(SqliteConnection db, SqliteTransaction tx, string key, string value)
    {
        await using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO cc_meta (key, value) VALUES ($k, $v)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value;
            """;
        cmd.Parameters.AddWithValue("$k", key);
        cmd.Parameters.AddWithValue("$v", value);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<string?> ReadMetaAsync(SqliteConnection db, SqliteTransaction tx, string key)
    {
        await using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT value FROM cc_meta WHERE key = $k;";
        cmd.Parameters.AddWithValue("$k", key);
        return (await cmd.ExecuteScalarAsync()) as string;
    }

    private static async Task WriteExternalMetaAsync(string dbPath, string key, string value)
    {
        await using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        }.ToString());
        await conn.OpenAsync();
        await using (var pragma = conn.CreateCommand())
        {
            pragma.CommandText = "PRAGMA busy_timeout = 5000;";
            await pragma.ExecuteNonQueryAsync();
        }
        await using var tx = conn.BeginTransaction(deferred: false);
        await ExecuteMetaUpsertAsync(conn, tx, key, value);
        await tx.CommitAsync();
    }

    private static async Task<long> CountMessagesAsync(SqliteConnection db, SqliteTransaction tx)
    {
        await using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT COUNT(*) FROM cc_messages;";
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    private static async Task<long> ReadPragmaInt64Async(SqliteConnection db, SqliteTransaction tx, string pragmaSql)
    {
        await using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = pragmaSql;
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    private static async Task<long> ReadDataVersionAsync(SqliteConnection db)
    {
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "PRAGMA main.data_version;";
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    private static async Task InsertSyntheticMessageAsync(string dbPath, string messageKey, string observedAt)
    {
        await using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        }.ToString());
        await conn.OpenAsync();
        await using (var pragma = conn.CreateCommand())
        {
            pragma.CommandText = "PRAGMA busy_timeout = 5000;";
            await pragma.ExecuteNonQueryAsync();
        }
        await using var tx = conn.BeginTransaction(deferred: false);
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO cc_messages (
                message_key, session_id, observed_at, model,
                input_tokens, output_tokens, cache_write_5m_tokens, cache_write_1h_tokens, cache_read_tokens,
                source_path
            ) VALUES (
                $k, 'synth-session', $at, 'claude-sonnet-4-5',
                100, 50, 0, 0, 0, '/synth/claude/session.jsonl'
            );
            """;
        cmd.Parameters.AddWithValue("$k", messageKey);
        cmd.Parameters.AddWithValue("$at", observedAt);
        await cmd.ExecuteNonQueryAsync();
        await tx.CommitAsync();
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
