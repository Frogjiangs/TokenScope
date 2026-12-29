using Microsoft.Data.Sqlite;
using TokenScope.Core.Harnesses;

public static partial class HarnessCoreAndDedupSpecs
{
    private static readonly DateTimeOffset UsageTime = new(2026, 12, 20, 14, 0, 4, TimeSpan.Zero);

    private static HarnessUsageEvent NativeCall(string sequence) => new()
    {
        EventKey = $"oc:windows:composer:{sequence}",
        HarnessId = HarnessIds.OpenCode,
        HarnessSourceTier = HarnessSourceTier.NativeResponseLedger,
        BillingProviderId = BillingProviderIds.OpenAi,
        SessionId = "composer",
        TurnId = sequence,
        ObservedAt = UsageTime,
        ModelRaw = "gpt-5",
        FreshInputTokens = 10,
        OutputTokens = 2,
        SourceLocatorHash = HarnessFingerprints.HashLocator("ledger-a"),
        SourcePosition = $"seq:{sequence}"
    };

    private static async Task UsageStoreRegressionAsync()
    {
        var root = CreateRoot("tokenscope-r48-usage-store");
        try
        {
            await WriteConnectionConfiguresSafePragmasAsync(root);
            await SameKeyBatchPersistsOneFactAsync(root);
            await Level3PairsSurviveReplayAsync(root);
            await ResponseIdentityReconciliationAsync(root);
            await CursorFinalizesOnlySameBubbleAsync(root);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task SameKeyBatchPersistsOneFactAsync(string root)
    {
        var first = NativeCall("1") with { FreshInputTokens = 15 };
        var copy = first with { SourceLocatorHash = HarnessFingerprints.HashLocator("ledger-b") };
        var conflict = first with { EventKey = "conflict", TurnId = "2" };
        var variant = conflict with { FreshInputTokens = 31 };
        var expected = CrossHarnessDeduplicator.CompareAuthority(conflict, variant) < 0 ? conflict : variant;

        foreach (var reverse in new[] { false, true })
        {
            var path = Path.Combine(root, $"same-key-{reverse}.db");
            var store = new HarnessUsageStore(path);
            var result = await store.UpsertUsageEventsAsync(reverse ? [copy, first] : [first, copy]);
            Expect(result is { InputCount: 2, InsertedCount: 1, UpdatedCount: 0, ActiveCount: 1, DuplicateCount: 1 },
                $"An event key was written twice or lost its repeated-input count: {result}.");

            store = new HarnessUsageStore(path);
            var replay = await store.UpsertUsageEventsAsync(reverse ? [first, copy] : [copy, first]);
            var saved = await store.GetEventByKeyAsync(first.EventKey);
            var overview = await store.GetUsageOverviewAsync();
            Expect(replay is { InsertedCount: 0, UpdatedCount: 0, ActiveCount: 1, DuplicateCount: 1 }
                && saved is { SupersedeState: HarnessSupersedeState.Active, SupersededByKey: null }
                && saved.SourceLocatorHash == new[] { first.SourceLocatorHash, copy.SourceLocatorHash }.Min(StringComparer.Ordinal)
                && await ScalarLongAsync(path, "SELECT count(*) FROM harness_usage_events;") == 1
                && overview.ActiveEventCount == 1 && overview.GlobalExactTokens.TotalTokens == 17,
                $"A replicated OpenCode event was lost or self-linked (reverse={reverse}).");

            var conflicting = await store.UpsertUsageEventsAsync(reverse ? [variant, conflict] : [conflict, variant]);
            var winner = await store.GetEventByKeyAsync(conflict.EventKey);
            var inMemory = CrossHarnessDeduplicator.Deduplicate(reverse ? [variant, conflict] : [conflict, variant]);
            Expect(conflicting is { ActiveCount: 1, DuplicateCount: 1, UpdatedCount: 0 }
                && winner is { SupersededByKey: null } && winner.Tokens == expected.Tokens
                && inMemory.GlobalActiveExactTokens == winner.Tokens
                && inMemory.Events.All(static row => row.SupersededByKey != row.EventKey)
                && winner.ContentFingerprint == HarnessFingerprints.ComputeContentFingerprint(expected),
                "A same-key conflict depended on input order or mixed two different observations.");
        }
    }

    private static async Task Level3PairsSurviveReplayAsync(string root)
    {
        var native = NativeCall("1");
        var secondNative = NativeCall("2");
        var otlp = native with
        {
            EventKey = "otlp-1",
            HarnessSourceTier = HarnessSourceTier.VerifiedOtlpGenAi,
            PlatformEnv = HarnessPlatformEnvs.OtlpLoopback,
            TurnId = null,
            TraceId = "0123456789abcdef0123456789abcdef",
            SpanId = "1111111111111111",
            OperationName = "chat",
            SourceLocatorHash = HarnessFingerprints.HashLocator("exporter"),
            SourcePosition = "span:1"
        };
        var sibling = otlp with { EventKey = "otlp-2", SpanId = "2222222222222222", SourcePosition = "span:2" };

        foreach (var split in new[] { true, false })
        foreach (var localFirst in new[] { true, false })
        {
            var path = Path.Combine(root, $"pair-{split}-{localFirst}.db");
            var store = new HarnessUsageStore(path);
            await store.UpsertRegistryEntryAsync(new HarnessRegistryEntry(
                HarnessIds.OpenCode, "windows", "OpenCode", HarnessSourceTier.NativeResponseLedger,
                HarnessDiscoveryKind.LocalProbe, HarnessInstallState.InstalledIdle, HarnessPlatformEnvs.Windows,
                null, native.SourceLocatorHash, UsageTime, null));
            var (first, last) = localFirst ? (native, otlp) : (otlp, native);
            if (split)
            {
                await store.UpsertUsageEventsAsync([first]);
                store = new HarnessUsageStore(path);
                var result = await store.UpsertUsageEventsAsync([last]);
                Expect(localFirst ? result.SupersededCount == 1 : result.ExistingRowsSuperseded == 1,
                    $"L3 failed to reconcile in production upsert (localFirst={localFirst}).");
            }
            else
            {
                var result = await store.UpsertUsageEventsAsync([first, last]);
                Expect(result is { ActiveCount: 1, SupersededCount: 1, ExistingRowsSuperseded: 0 },
                    $"Incorrect same-batch L3 counts: {result}.");
            }

            store = new HarnessUsageStore(path);
            var saved = await store.GetEventByKeyAsync(otlp.EventKey);
            Expect(saved is { SupersedeState: HarnessSupersedeState.SupersededByHigherTier }
                && saved.SupersededByKey == native.EventKey
                && (await store.GetEventByKeyAsync(native.EventKey))?.SupersedeState == HarnessSupersedeState.Active
                && (await store.GetUsageOverviewAsync()).GlobalExactTokens.TotalTokens == 12,
                $"L3 failed to retain a single 12-token call (split={split}, localFirst={localFirst}).");

            // A new identical span plus the old winner in the same batch must not create a second link.
            var extra = await store.UpsertUsageEventsAsync([sibling, native]);
            var replay = await new HarnessUsageStore(path).UpsertUsageEventsAsync([otlp, sibling, native]);
            var two = await store.GetUsageOverviewAsync();
            Expect(extra.InsertedCount == 1 && extra.ExistingRowsSuperseded == 0
                && replay is { InsertedCount: 0, UpdatedCount: 0, ExistingRowsSuperseded: 0, ActiveCount: 2 }
                && (await store.GetEventByKeyAsync(sibling.EventKey))?.SupersedeState == HarnessSupersedeState.Active
                && two.ActiveEventCount == 2 && two.GlobalExactTokens.TotalTokens == 24,
                "Replaying a matched native event swallowed a distinct simultaneous chat span.");

            await store.UpsertUsageEventsAsync([secondNative]);
            var again = await store.UpsertUsageEventsAsync([sibling, secondNative, native, otlp]);
            Expect(again is { ActiveCount: 2, SupersededCount: 2, UpdatedCount: 0 }
                && (await store.GetEventByKeyAsync(otlp.EventKey))?.SupersededByKey == native.EventKey
                && (await store.GetEventByKeyAsync(sibling.EventKey))?.SupersededByKey == secondNative.EventKey
                && (await store.GetUsageOverviewAsync()).GlobalExactTokens.TotalTokens == 24,
                "Two equal calls lost their one-to-one links after replay.");
        }

        var lowsFirst = new HarnessUsageStore(Path.Combine(root, "two-spans.db"));
        await lowsFirst.UpsertUsageEventsAsync([sibling, otlp]);
        await lowsFirst.UpsertUsageEventsAsync([native]);
        var repeated = await new HarnessUsageStore(lowsFirst.DatabasePath).UpsertUsageEventsAsync([native]);
        Expect(repeated.ExistingRowsSuperseded == 0
            && (await lowsFirst.GetUsageOverviewAsync()).GlobalExactTokens.TotalTokens == 24,
            "A second write of the same T1 consumed a second T2.");

        var highsFirst = new HarnessUsageStore(Path.Combine(root, "two-local.db"));
        await highsFirst.UpsertUsageEventsAsync([secondNative, native]);
        await highsFirst.UpsertUsageEventsAsync([otlp]);
        await highsFirst.UpsertUsageEventsAsync([sibling]);
        Expect(await ScalarLongAsync(highsFirst.DatabasePath,
            "SELECT count(DISTINCT superseded_by_key) FROM harness_usage_events;") == 2
            && (await highsFirst.GetUsageOverviewAsync()).GlobalExactTokens.TotalTokens == 24,
            "The second span reused an occupied T1 instead of matching the other T1.");

        var edges = new HarnessUsageStore(Path.Combine(root, "edges.db"));
        await edges.UpsertUsageEventsAsync([native]);
        await edges.UpsertUsageEventsAsync([otlp with { ObservedAt = UsageTime.AddSeconds(-5) }]);
        await edges.UpsertUsageEventsAsync([sibling with { ObservedAt = UsageTime.AddSeconds(5) }]);
        Expect((await edges.GetUsageOverviewAsync()).GlobalExactTokens.TotalTokens == 24,
            "The opposite edge of the time window hid an existing link.");

        var ids = new HarnessUsageStore(Path.Combine(root, "distinct-responses.db"));
        await ids.UpsertUsageEventsAsync([native with { ResponseId = "resp-1" }, otlp with { ResponseId = "resp-2" }]);
        Expect((await ids.GetUsageOverviewAsync()).GlobalExactTokens.TotalTokens == 24,
            "A fallback tuple overruled distinct upstream response IDs.");

        var parallel = new HarnessUsageStore(Path.Combine(root, "parallel.db"));
        await parallel.UpsertUsageEventsAsync([native]);
        var peer = new HarnessUsageStore(parallel.DatabasePath);
        await peer.EnsureSchemaAsync();
        var writes = await Task.WhenAll(
            Task.Run(() => parallel.UpsertUsageEventsAsync([otlp])),
            Task.Run(() => peer.UpsertUsageEventsAsync([sibling])));
        Expect(writes.Sum(static result => result.SupersededCount) == 1
            && writes.Sum(static result => result.ActiveCount) == 1
            && (await peer.GetUsageOverviewAsync()).GlobalExactTokens.TotalTokens == 24,
            "Concurrent writers reused the same native observation.");

        var chunks = new HarnessUsageStore(Path.Combine(root, "chunk-boundary.db"));
        var batch = Enumerable.Range(1, HarnessUsageStore.DefaultWriteBatchSize - 1)
            .Select(i => native with { EventKey = $"unrelated-{i}", SessionId = $"other-{i}" }).ToList();
        batch.AddRange([sibling, native, otlp, native]);
        var chunked = await chunks.UpsertUsageEventsAsync(batch);
        Expect(chunked.DuplicateCount == 1 && chunked.SupersededCount == 1
            && chunked.ActiveCount == HarnessUsageStore.DefaultWriteBatchSize + 1
            && (await chunks.GetUsageOverviewAsync()).GlobalExactTokens.TotalTokens == 12L * chunked.ActiveCount,
            "A transaction boundary lost a tuple match or wrote a repeated key twice.");
    }

    private static async Task CursorFinalizesOnlySameBubbleAsync(string root)
    {
        var provisional = NativeCall("bubble") with
        {
            EventKey = "cursor:windows:composer:bubble",
            HarnessId = HarnessIds.Cursor,
            HarnessSourceTier = HarnessSourceTier.WrapperHarnessTurn,
            SourceLocatorHash = HarnessFingerprints.HashLocator("cursor-db"),
            SourcePosition = "rowid:1",
            Exactness = HarnessExactness.Partial,
            FreshInputTokens = 4,
            OutputTokens = 0
        };
        var final = provisional with
        {
            SourcePosition = "rowid:9",
            Exactness = HarnessExactness.Exact,
            FreshInputTokens = 7,
            CachedInputTokens = 2,
            CacheWrite5mTokens = 1,
            OutputTokens = 2,
            CostUsd = 0.125m
        };
        var path = Path.Combine(root, "finalize.db");
        var store = new HarnessUsageStore(path);
        await store.UpsertUsageEventsAsync([provisional]);
        Expect((await store.GetUsageOverviewAsync()).GlobalPartialTokens.TotalTokens == 4,
            "Missing nonzero provisional Cursor usage.");

        foreach (var unrelated in new[]
        {
            final with { SourceLocatorHash = HarnessFingerprints.HashLocator("other-db") },
            final with { TurnId = "other-bubble" },
            final with { SessionId = "other-composer" },
            final with { HarnessId = HarnessIds.Cline },
            final with { Exactness = HarnessExactness.Estimated }
        })
        {
            var rejected = await store.UpsertUsageEventsAsync([unrelated]);
            Expect(rejected.UpdatedCount == 0
                && (await store.GetEventByKeyAsync(provisional.EventKey))?.ContentFingerprint
                    == HarnessFingerprints.ComputeContentFingerprint(provisional),
                "Unrelated evidence changed the Cursor bubble or its fingerprint.");
        }

        store = new HarnessUsageStore(path);
        var upgrade = await store.UpsertUsageEventsAsync([final]);
        var overview = await store.GetUsageOverviewAsync();
        var persisted = await store.GetEventByKeyAsync(final.EventKey);
        Expect(upgrade is { InsertedCount: 0, UpdatedCount: 1, ActiveCount: 1 }
            && persisted is { Exactness: HarnessExactness.Exact, SupersededByKey: null }
            && persisted.Tokens == final.Tokens && persisted.SourcePosition == final.SourcePosition
            && persisted.ContentFingerprint == HarnessFingerprints.ComputeContentFingerprint(final)
            && overview.ActiveEventCount == 1 && overview.GlobalExactTokens.TotalTokens == 12
            && overview.GlobalPartialTokens.IsZero && overview.GlobalExactCostUsd == final.CostUsd
            && await ScalarLongAsync(path, "SELECT total_tokens FROM harness_usage_events;") == 12,
            "Cursor finalization did not atomically replace the partial breakdown and total.");

        store = new HarnessUsageStore(path);
        foreach (var retry in new[] { provisional, final, final with { FreshInputTokens = 99 } })
        {
            var result = await store.UpsertUsageEventsAsync([retry]);
            Expect(result is { InsertedCount: 0, UpdatedCount: 0 }
                && await store.GetEventByKeyAsync(final.EventKey) == persisted,
                "A replay overwrote the final Cursor event.");
        }

        foreach (var reverse in new[] { true, false })
        {
            var batch = new HarnessUsageStore(Path.Combine(root, $"cursor-batch-{reverse}.db"));
            await batch.UpsertUsageEventsAsync(reverse ? [final, provisional] : [provisional, final]);
            var summary = await batch.GetUsageOverviewAsync();
            Expect(summary.GlobalExactTokens.TotalTokens == 12 && summary.GlobalPartialTokens.IsZero,
                "A same-key Cursor batch did not retain its exact observation.");
        }

        var other = new HarnessUsageStore(Path.Combine(root, "other.db"));
        var cline = provisional with { HarnessId = HarnessIds.Cline, EventKey = "cline:1" };
        await other.UpsertUsageEventsAsync([cline]);
        await other.UpsertUsageEventsAsync([cline with { Exactness = HarnessExactness.Exact, FreshInputTokens = 99 }]);
        var unchanged = await other.GetUsageOverviewAsync();
        Expect(unchanged.GlobalPartialTokens.TotalTokens == 4 && unchanged.GlobalExactTokens.IsZero,
            "A non-Cursor replay received a Cursor-only measurement upgrade.");
    }

    private static async Task WriteConnectionConfiguresSafePragmasAsync(string root)
    {
        var path = Path.Combine(root, "pragmas.db");
        var store = new HarnessUsageStore(path);
        await using var conn = await store.OpenAsync(CancellationToken.None);

        static async Task<long> ReadPragmaAsync(SqliteConnection db, string sql)
        {
            await using var cmd = db.CreateCommand();
            cmd.CommandText = sql;
            return Convert.ToInt64(await cmd.ExecuteScalarAsync());
        }

        var busyTimeout = await ReadPragmaAsync(conn, "PRAGMA busy_timeout;");
        var foreignKeys = await ReadPragmaAsync(conn, "PRAGMA foreign_keys;");
        var synchronous = await ReadPragmaAsync(conn, "PRAGMA synchronous;");
        var walAutoCheckpoint = await ReadPragmaAsync(conn, "PRAGMA wal_autocheckpoint;");
        var mmapSize = await ReadPragmaAsync(conn, "PRAGMA mmap_size;");
        Expect(
            busyTimeout == 5000
            && foreignKeys == 1
            && synchronous == 2
            && walAutoCheckpoint == 8192
            && mmapSize > 0,
            $"HarnessUsageStore write connection PRAGMAs drifted: busy_timeout={busyTimeout}, foreign_keys={foreignKeys}, synchronous={synchronous}, wal_autocheckpoint={walAutoCheckpoint}, mmap_size={mmapSize}.");
    }
}
