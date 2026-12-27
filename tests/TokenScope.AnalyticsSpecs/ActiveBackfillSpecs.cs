using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Collectors;
using TokenScope.Core.Configuration;
using TokenScope.Core.Domain;
using TokenScope.Core.History;
using TokenScope.Core.Hosting;
using TokenScope.Core.Ingestion;
using TokenScope.Core.IO;
using TokenScope.Core.Monitoring;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;

public static class ActiveBackfillSpecs
{
    private const string Session = "35500000-0000-0000-0000-000000000355";
    private static readonly DateTimeOffset At = DateTimeOffset.UtcNow.AddMinutes(-5);

    public static async Task RunAsync()
    {
        foreach (var primary in new[] { false, true })
        foreach (var fingerprint in new[] { false, true })
            await CatchUpAsync(primary, fingerprint);
        await SealedRootsAsync();
        await MissingAndRenamedAsync();
        await TailWitnessAsync();
        await StagedCasAsync();
        await CorruptV10Async();
        await BudgetAndConflictAsync();
        await RootBoundaryAsync();
        await GrowingRaceAsync();
        await BusySequenceAsync();
        await CasAndRestartAsync();
        await ApiAsync();
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    private static string Meta => JsonSerializer.Serialize(new
    {
        timestamp = At, type = "session_meta", payload = new { id = Session, cwd = @"C:\fixture" }
    });

    private static string Line(int n, int? seconds = null)
    {
        var total = new { input_tokens = n, output_tokens = 0, total_tokens = n };
        return JsonSerializer.Serialize(new
        {
            timestamp = At.AddSeconds(seconds ?? n), type = "event_msg",
            payload = new
            {
                type = "token_count",
                info = new { total_token_usage = total, last_token_usage = total, model_context_window = 10000 },
                rate_limits = new
                {
                    primary = new { used_percent = n, window_minutes = 300, resets_at = At.AddHours(4).ToUnixTimeSeconds() },
                    secondary = new { used_percent = n, window_minutes = 10080, resets_at = At.AddDays(3).ToUnixTimeSeconds() }
                }
            }
        });
    }

    private sealed class Fixture : IAsyncDisposable
    {
        internal readonly string Root = Directory.CreateTempSubdirectory("TokenScope-active-").FullName;
        internal string PathName => Path.Combine(Root, $"rollout-{Session}.jsonl");
        internal string Database => Path.Combine(Root, "test.db");
        internal readonly CodexEventParser Parser = new();
        internal readonly SnapshotRevisionTracker Tracker = new();
        internal readonly TelemetryRepository Repo;
        internal readonly CodexHistoryBackfill Tokens;
        internal readonly CodexQuotaHistoryBackfill Quota;
        internal int Guarded;
        internal int TriggerHits;
        internal Action? BeforePublish;
        internal HistoryBackfillOptions Options => new()
        {
            SessionsRoot = Root, Enabled = true, OnlyWhenIdle = true,
            MinimumFileAge = TimeSpan.FromSeconds(120), MaxLineBytes = 65536, ReadChunkBytes = 327680
        };

        public Fixture()
        {
            Repo = new(Database, Tracker)
            {
                ActiveWriteConnectionOpened = connection =>
                {
                    GuardActiveWriter(connection);
                    BeforePublish?.Invoke();
                }
            };
            Tokens = new(Parser, Repo);
            Quota = new(Parser, Repo);
        }

        internal void GuardActiveWriter(SqliteConnection connection)
        {
            // TEMP triggers survive a pooled close; the managed counter function does not.
            SqliteConnection.ClearPool(connection);
            connection.CreateFunction("count_guard_hit", () => ++TriggerHits);
            Guard(connection);
            Guarded++;
        }

        public async Task SeedAsync(string prefix, string tail = "")
        {
            await Repo.InitializeAsync();
            await File.WriteAllTextAsync(PathName, prefix + tail);
            await Repo.UpsertSessionAsync(new SessionSnapshot
            {
                Provider = "codex", SessionId = Session, SourcePath = PathName, LastEventAt = At
            });
            await CollectorAsync(Encoding.UTF8.GetByteCount(prefix));
        }

        public async Task CollectorAsync(long offset)
        {
            var file = new FileInfo(PathName);
            await Repo.UpsertCheckpointAsync(new(PathName, offset, file.Length, file.LastWriteTimeUtc,
                offset < file.Length ? "incomplete_tail" : null, DateTimeOffset.UtcNow));
            await Repo.UpsertSourceContinuityMarkerAsync(new("collector", PathName, offset,
                await SourceContinuityFingerprint.ComputeAsync(PathName, offset), DateTimeOffset.UtcNow));
            Repo.NotifyActiveSource(PathName);
        }

        public async Task<HistoryBackfillCheckpoint> CheckpointAsync() =>
            await Repo.GetHistoryBackfillCheckpointAsync(PathName) ?? throw new InvalidOperationException(
                "Missing history checkpoint: " + Repo.ActiveTokens.Snapshot(null).Reason);

        public ValueTask DisposeAsync()
        {
            Repo.ClearIdleConnectionPool();
            Directory.Delete(Root, true);
            return ValueTask.CompletedTask;
        }
    }

    private static readonly string[] ProtectedTables = ["token_samples", "history_token_fingerprints",
        "history_fingerprint_v10_sources", "history_fingerprint_v10_chunks", "history_fingerprint_v10_delta"];

    private static void Guard(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA recursive_triggers = ON;";
        command.ExecuteNonQuery();
        foreach (var table in ProtectedTables)
        foreach (var operation in new[] { "UPDATE", "DELETE" })
        {
            var name = $"abort_{table}_{operation}";
            command.CommandText = $"""
                CREATE TEMP TRIGGER IF NOT EXISTS {name} BEFORE {operation} ON main.{table}
                BEGIN SELECT count_guard_hit(); SELECT RAISE(ABORT, '{name}'); END;
                """;
            command.ExecuteNonQuery();
        }
    }

    private static List<string> ReadRows(SqliteConnection connection, string table)
    {
        using var query = connection.CreateCommand();
        query.CommandText = $"SELECT * FROM {table} ORDER BY 1,2,3;";
        using var reader = query.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read())
        {
            var values = new object[reader.FieldCount];
            reader.GetValues(values);
            rows.Add(JsonSerializer.Serialize(values));
        }
        return rows;
    }

    private static void AssertAppendOnly(SqliteConnection connection, string table,
        string update, string delete)
    {
        var before = ReadRows(connection, table);
        Check(before.Count > 0, "Negative trigger control lacked a row: " + table);
        foreach (var sql in new[] { update, delete })
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            var name = $"abort_{table}_{sql.Split(' ')[0]}";
            try
            {
                command.ExecuteNonQuery();
                throw new InvalidOperationException("Missed " + name);
            }
            catch (SqliteException error) when (error.SqliteExtendedErrorCode == 1811)
            {
                Check(error.Message.Contains(name, StringComparison.Ordinal), "Wrong guard: " + error.Message);
            }
            var after = ReadRows(connection, table);
            Check(after.Count == before.Count && after.SequenceEqual(before), "Guard changed " + table);
        }
    }

    private static async Task CatchUpAsync(bool primary, bool fingerprint)
    {
        await using var fixture = new Fixture();
        var repo = fixture.Repo;
        var path = fixture.PathName;
        var prefix = Meta + "\r\n" + Line(10) + "\n" + Line(20) + "\n";
        var fragment = Line(30);
        await fixture.SeedAsync(prefix, fragment[..^3]);
        var first = fixture.Parser.Parse(path, Line(10), includeContent: false)!;
        var total = first.TotalTokenUsage!;
        var logical = EventKeyFactory.CreateLogicalToken("codex", Session, 0);
        var baseline = new TokenSample(first.EventKey, "codex", Session, first.Timestamp,
            total, null, true, ProvenanceGrade.LocalExact)
        {
            LogicalEventKey = fingerprint ? logical : null,
            TokenOrdinal = fingerprint ? 0 : null,
            SemanticFingerprint = fingerprint
                ? EventKeyFactory.CreateTokenSemanticFingerprint(first.Timestamp, total, first.LastTokenUsage, first.ContextWindow)
                : null
        };
        Check(await repo.InsertTokenSampleAsync(baseline), "Missing collector baseline.");
        await repo.UpsertHistoryTokenFingerprintsAsync(
            [new(path, 0, total, first.LastTokenUsage, first.ContextWindow)]);
        await repo.CompactHistoryFingerprintSourcesAsync();
        if (primary) await repo.PromoteHistoryFingerprintV10Async(dropLegacyRows: false);
        var before = fixture.Tracker.Capture();
        var result = await fixture.Tokens.RunBatchAsync(fixture.Options, false);
        var state = await fixture.CheckpointAsync();
        Check(result.CommittedCompleteLines == 3 && state.ByteOffset == Encoding.UTF8.GetByteCount(prefix)
            && state.State == "paused" && state.PendingReason == "collector_pending"
            && state.ParseErrors == 0 && result.ExactSamplesWritten == 1 && state.ExactSamples == 1,
            $"Collector prefix: {result}, {state}");
        Check((await repo.GetHistoryTokenFingerprintsAsync(path)).Count == 2, "Clean archive hid the active append.");
        var after = fixture.Tracker.Capture();
        Check(after.InputRevisions.Codex == before.InputRevisions.Codex + 1
            && after.InputRevisions.Backfill == before.InputRevisions.Backfill + 1, "Non-atomic revisions.");
        var quota = await fixture.Quota.RunBatchAsync(fixture.Options, false);
        Check(quota.CommittedCompleteLines == 3 && quota.QuotaSamples == 4 && !quota.Complete,
            "Quota did not progress through its independent primary/secondary windows.");
        await fixture.Tokens.PublishActiveManifestAsync(null, default);
        Check(repo.ActiveManifest.PendingBaseline, "Unpromoted cold start disappeared.");
        var nextAttempt = DateTimeOffset.UtcNow.AddSeconds(2);
        await repo.PublishActiveManifestAsync(nextAttempt, default);
        var stalled = fixture.Tracker.Capture();
        await repo.PublishActiveManifestAsync(nextAttempt.AddSeconds(30), default);
        Check(fixture.Tracker.Capture().InputRevisions.Backfill == stalled.InputRevisions.Backfill
            && repo.ActiveManifest.Token.NextAttemptAt == nextAttempt.AddSeconds(30)
            && repo.ActiveManifest.Quota.NextAttemptAt == nextAttempt.AddSeconds(30),
            "Changing only the retry time advanced Backfill or left stale scheduling data.");
        for (var i = 0; i < 30; i++)
        {
            var idle = await fixture.Tokens.RunBatchAsync(fixture.Options, false);
            var idleQuota = await fixture.Quota.RunBatchAsync(fixture.Options, false);
            Check(!fixture.Tokens.HasActiveWork && !idle.CanContinue && !idleQuota.CanContinue
                && idle.CommittedCompleteLines == 0 && idleQuota.CommittedCompleteLines == 0
                && (i == 0 || idle.BytesInspected == 0) && idleQuota.BytesInspected == 0,
                "Unchanged partial line was replayed.");
        }
        Check(fixture.Tracker.Capture() == stalled, "No-op replay advanced revisions.");
        var sweep = fixture.Options with { ScheduledSweep = true };
        await fixture.Tokens.RunBatchAsync(sweep, true);
        await fixture.Quota.RunBatchAsync(sweep, true);
        Check(!fixture.Tokens.HasActiveWork, "An idle sweep requeued an unchanged tail.");
        await File.AppendAllTextAsync(path, fragment[^3..] + "\n" + Line(40)[..^2]);
        var partial = await fixture.Tokens.RunBatchAsync(fixture.Options, false);
        state = await fixture.CheckpointAsync();
        Check(partial.CommittedCompleteLines == 1 && state.State == "paused" && state.ParseErrors == 0
            && state.PendingReason == "incomplete_tail"
            && state.ByteOffset == Encoding.UTF8.GetByteCount(prefix + fragment + "\n"), "Partial LF checkpoint.");
        await File.AppendAllTextAsync(path, Line(40)[^2..] + "\n");
        var final = await fixture.Tokens.RunBatchAsync(fixture.Options, false);
        state = await fixture.CheckpointAsync();
        Check(final.CommittedCompleteLines == 1 && state.State == "complete" && state.ParseErrors == 0
            && state.ByteOffset == new FileInfo(path).Length, "Completed fragment counted incorrectly.");
        Check((await fixture.Quota.RunBatchAsync(fixture.Options, false)).QuotaSamples == 4,
            "Quota did not catch up after growth.");
        Check(fixture.Guarded == 5, "An active publish bypassed the guard connection.");
        await fixture.Tokens.PublishActiveManifestAsync(null, default);
        Check(repo.ActiveManifest.PendingBaseline && repo.ActiveManifest.Token.ScannedPercent == 100,
            "Byte completion was confused with ledger coverage.");
        Check(fixture.TriggerHits == 0, "An active writer attempted to modify protected history.");
        VerifyGuards(fixture, primary);
        if (!primary)
        {
            Check((await repo.GetHistoryFingerprintCompactionStatusAsync()).DirtySources == 1,
                "Shadow append did not flag the clean source for compaction.");
            var compacted = await repo.CompactHistoryFingerprintSourcesAsync();
            Check(compacted.SourcesCompacted == 1 && compacted.SourcesRemaining == 0
                && (await repo.PromoteHistoryFingerprintV10Async(dropLegacyRows: false)).IsMatch,
                "Shadow append prevented parity and promotion.");
        }
        var offset = state.ByteOffset;
        await File.WriteAllTextAsync(path, Meta + "\n");
        repo.NotifyActiveSource(path);
        await fixture.Tokens.RunBatchAsync(fixture.Options, false);
        Check((await fixture.CheckpointAsync()).ByteOffset == offset
            && repo.ActiveTokens.Snapshot(null).InvalidatedBytes == new FileInfo(path).Length,
            "Truncation reset a trusted cursor.");
    }

    private static void VerifyGuards(Fixture fixture, bool primary)
    {
        Check(Path.GetFullPath(fixture.Database).StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase),
            "A-8 requires isolated temporary storage.");
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = fixture.Database, Mode = SqliteOpenMode.ReadWrite, Pooling = false
        }.ToString());
        connection.Open();
        var hits = 0;
        connection.CreateFunction("count_guard_hit", () => ++hits);
        Guard(connection);
        using var check = connection.CreateCommand();
        check.CommandText = """
            SELECT count(*)=4 AND sum(is_baseline)=1 AND sum(delta_total_tokens)=30
                AND (SELECT count(*) FROM history_backfill_issues WHERE kind='pending_baseline_promotion')=1
            FROM token_samples;
            """;
        Check(Convert.ToInt32(check.ExecuteScalar()) == 1, "Duplicate samples or baseline double charge.");
        AssertAppendOnly(connection, "token_samples",
            "UPDATE token_samples SET total_tokens=-1;",
            "DELETE FROM token_samples;");
        AssertAppendOnly(connection, "history_token_fingerprints",
            "UPDATE history_token_fingerprints SET total_tokens=-1;",
            "DELETE FROM history_token_fingerprints;");
        AssertAppendOnly(connection, "history_fingerprint_v10_sources",
            "UPDATE history_fingerprint_v10_sources SET state='dirty';",
            "DELETE FROM history_fingerprint_v10_sources;");
        AssertAppendOnly(connection, "history_fingerprint_v10_chunks",
            "UPDATE history_fingerprint_v10_chunks SET fingerprint_count=0;",
            "DELETE FROM history_fingerprint_v10_chunks;");
        if (primary) AssertAppendOnly(connection, "history_fingerprint_v10_delta",
            "UPDATE history_fingerprint_v10_delta SET total_tokens=-1;",
            "DELETE FROM history_fingerprint_v10_delta;");
        Check(hits == (primary ? 10 : 8), "Guard counter missed a negative control.");
        check.CommandText = "EXPLAIN QUERY PLAN " + TelemetryRepository.ActiveSampleLookupSql;
        foreach (var key in new[] { "$keys", "$times", "$ordinals" })
            check.Parameters.AddWithValue(key, "[]");
        check.Parameters.AddWithValue("$session", Session);
        check.Parameters.AddWithValue("$epoch", TelemetryRepository.CurrentQualityEpoch);
        using var plan = check.ExecuteReader();
        var steps = new List<string>();
        while (plan.Read()) steps.Add(plan.GetString(3));
        Check(!steps.Any(step => step.Contains("SCAN token_samples", StringComparison.OrdinalIgnoreCase))
            && steps.Any(step => step.Contains("ix_token_samples_session_time") && step.Contains("observed_at=?"))
            && steps.Any(step => step.Contains("ux_token_samples_logical_event")),
            "Unindexed active lookup: " + string.Join("; ", steps));
    }

    private static HistoryBackfillCheckpoint Deferred(FileInfo file) =>
        new(file.FullName, 0, file.Length, file.LastWriteTimeUtc, "invalidated",
            "targeted_root_deferred:collector_not_at_eof:old", Session, null, false, 0, 0, 0, 0, At, null);

    private static async Task SealedRootsAsync()
    {
        foreach (var archived in new[] { true, false })
        {
            await using var fixture = new Fixture();
            var repo = fixture.Repo;
            var path = fixture.PathName;
            await fixture.SeedAsync(Meta + "\n" + Line(10) + "\n");
            var file = new FileInfo(path);
            var options = fixture.Options with { MinimumFileAge = TimeSpan.Zero };
            if (archived)
                options = options with
                {
                    SessionsRoot = Directory.CreateDirectory(Path.Combine(fixture.Root, "sessions")).FullName,
                    AdditionalSessionsRoots = [fixture.Root]
                };
            else
            {
                await repo.UpsertCheckpointAsync(new(path, file.Length, file.Length, file.LastWriteTimeUtc,
                    "startup_cold_replay_deferred", DateTimeOffset.UtcNow));
                await repo.UpsertSourceContinuityMarkerAsync(new("collector", path, file.Length,
                    await SourceContinuityFingerprint.ComputeLegacyVersion1ForCompatibilityAsync(
                        path, file.Length, default), DateTimeOffset.UtcNow));
            }
            await repo.UpsertHistoryBackfillCheckpointAsync(Deferred(file));
            await fixture.Tokens.RestoreActiveSourcesAsync(options, default);
            Check(!repo.ActiveTokens.Owns(path, options), "Restore captured a sealed-only root.");
            var active = await fixture.Tokens.RunBatchAsync(options, false);
            Check(active.CommittedCompleteLines == 0 && !repo.ActiveTokens.Owns(path, options),
                "A signal captured a sealed-only root.");
            await fixture.Tokens.RunBatchAsync(options with { ScheduledSweep = true }, true);
            var checkpoint = await fixture.CheckpointAsync();
            Check(checkpoint.State == "complete" && checkpoint.ByteOffset == file.Length
                && repo.ActiveTokens.Snapshot(null).FileCount == (archived ? 0 : 1),
                $"Sealed root starved: archived={archived}, {checkpoint}");
        }
    }

    private static async Task MissingAndRenamedAsync()
    {
        await using var fixture = new Fixture();
        await fixture.SeedAsync(Meta + "\n" + Line(10) + "\n");
        var file = new FileInfo(fixture.PathName);
        await fixture.Repo.UpsertHistoryBackfillCheckpointAsync(Deferred(file));
        fixture.BeforePublish = () => File.Move(file.FullName, file.FullName + ".archived");
        var moved = await fixture.Tokens.RunBatchAsync(fixture.Options, false);
        Check(moved.CommittedCompleteLines == 0 && !File.Exists(file.FullName)
            && (await fixture.CheckpointAsync()).ByteOffset == 0
            && fixture.Repo.ActiveTokens.Snapshot(null).FileCount == 0
            && !fixture.Repo.ActiveTokens.Owns(file.FullName, fixture.Options),
            "An active reader prevented archival or retained a ghost.");
        var restarted = new TelemetryRepository(fixture.Database);
        var replay = new CodexHistoryBackfill(fixture.Parser, restarted);
        await replay.RestoreActiveSourcesAsync(fixture.Options, default);
        await replay.PublishActiveManifestAsync(null, default);
        Check(!replay.HasActiveWork && restarted.ActiveManifest.Token is { FileCount: 0, State: "complete" }
            && restarted.ActiveManifest.Quota is { FileCount: 0, State: "complete" },
            "Missing history file restored as blocked.");
    }

    private static async Task TailWitnessAsync()
    {
        foreach (var quota in new[] { false, true })
        {
            await using var fixture = new Fixture();
            await fixture.SeedAsync(Meta + "\n" + Line(10) + "\n");
            var path = fixture.PathName;
            // The write connection opens after full verification. Preserve length,
            // identity and LF so only the bounded tail witness detects this race.
            fixture.BeforePublish = () =>
            {
                fixture.BeforePublish = null;
                using var writer = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
                writer.Position = writer.Length - 2;
                writer.WriteByte((byte)' ');
            };
            var lines = quota
                ? (await fixture.Quota.RunBatchAsync(fixture.Options, false)).CommittedCompleteLines
                : (await fixture.Tokens.RunBatchAsync(fixture.Options, false)).CommittedCompleteLines;
            var scope = quota ? "quota-history" : "history";
            Check(lines == 0 && await fixture.Repo.GetSourceContinuityMarkerAsync(scope, path) is null
                && await fixture.Repo.GetSourceContinuityMarkerAsync(scope + "-invalidated", path) is not null,
                "Changed tail committed after full verification: " + scope);
        }
    }

    private static async Task StagedCasAsync()
    {
        await using var fixture = new Fixture();
        var path = fixture.PathName;
        var padding = JsonSerializer.Serialize(new { type = "response_item", payload = new string('x', 50000) });
        await fixture.SeedAsync(Meta + "\n" + Line(10) + "\n" + string.Concat(Enumerable.Repeat(padding + "\n", 8)));
        Check((await fixture.Tokens.RunBatchAsync(fixture.Options, false)).CanContinue, "Root did not stage.");
        await fixture.Repo.UpsertHistoryBackfillCheckpointAsync(Deferred(new FileInfo(path)));
        var retry = await fixture.Tokens.RunBatchAsync(fixture.Options, false);
        Check(retry.CommittedCompleteLines == 0 && retry.CanContinue
            && await fixture.Repo.GetSourceContinuityMarkerAsync("history-invalidated", path) is null,
            "Staging CAS invalidated a sound source.");
        await fixture.Tokens.RunBatchAsync(fixture.Options, false);
        Check((await fixture.Tokens.RunBatchAsync(fixture.Options, false)).CommittedCompleteLines == 10,
            "Stale root was not discarded and refetched.");
    }

    private static async Task CorruptV10Async()
    {
        await using var fixture = new Fixture();
        await fixture.SeedAsync(Meta + "\n" + Line(10) + "\n");
        await fixture.Repo.PromoteHistoryFingerprintV10Async(dropLegacyRows: false);
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = fixture.Database, Mode = SqliteOpenMode.ReadWrite, Pooling = false
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO history_fingerprint_v10_sources
                (quality_epoch,replay_contract_version,source_path,state,active_generation,
                 fingerprint_count,sequence_sha256,updated_at)
            VALUES ($epoch,$contract,$path,'clean',1,1,'bad',CURRENT_TIMESTAMP);
            """;
        command.Parameters.AddWithValue("$epoch", TelemetryRepository.CurrentQualityEpoch);
        command.Parameters.AddWithValue("$contract", TelemetryRepository.CurrentHistoryReplayContract);
        command.Parameters.AddWithValue("$path", fixture.PathName);
        command.ExecuteNonQuery();
        var result = await fixture.Tokens.RunBatchAsync(fixture.Options, false);
        Check(result.CommittedCompleteLines == 0 && fixture.Repo.ActiveTokens.Snapshot(null).Reason == "conflict"
            && await fixture.Repo.GetSourceContinuityMarkerAsync("history-invalidated", fixture.PathName) is null
            && await fixture.Repo.GetHistoryBackfillCheckpointAsync(fixture.PathName) is null,
            "A v10 decode error poisoned the source or leaked a commit.");
    }

    private static async Task BudgetAndConflictAsync()
    {
        await using var fixture = new Fixture();
        var path = fixture.PathName;
        var padding = JsonSerializer.Serialize(new { type = "response_item", payload = new string('a', 50000) });
        var prefix = Meta + "\n" + Line(10) + "\n" + string.Concat(Enumerable.Repeat(padding + "\n", 8));
        await fixture.SeedAsync(prefix);
        var stage = await fixture.Tokens.RunBatchAsync(fixture.Options, false);
        Check(stage.CommittedCompleteLines == 0 && stage.CanContinue
            && await fixture.Repo.GetHistoryBackfillCheckpointAsync(path) is null,
            "A staged root was counted as durable.");
        var published = await fixture.Tokens.RunBatchAsync(fixture.Options, false);
        Check(published.CommittedCompleteLines == 10, "Root publication did not include staged lines.");
        var suffix = string.Concat(Enumerable.Repeat(padding + "\r\n", 8));
        await File.AppendAllTextAsync(path, suffix);
        fixture.Repo.NotifyActiveSource(path);
        var budget = await fixture.Tokens.RunBatchAsync(fixture.Options, false);
        Check(budget.CommittedCompleteLines == 6 && budget.CanContinue
            && (await fixture.CheckpointAsync()).PendingReason == "budget_paused", "Budget confused with EOF.");
        Check((await fixture.Tokens.RunBatchAsync(fixture.Options, false)).CommittedCompleteLines == 2,
            "Budget pause required file growth.");
        var checkpoint = await fixture.CheckpointAsync();
        await File.AppendAllTextAsync(path, Line(20) + "\n" + Line(30) + "\n");
        var conflicting = new TokenSample("foreign", "codex", Session, At, TokenUsage.Empty, null, true,
            ProvenanceGrade.LocalExact)
        {
            LogicalEventKey = EventKeyFactory.CreateLogicalToken("codex", Session, 2),
            TokenOrdinal = 2, SemanticFingerprint = "conflict"
        };
        await fixture.Repo.InsertTokenSampleAsync(conflicting);
        var fence = fixture.Tracker.Capture();
        fixture.Repo.NotifyActiveSource(path);
        var conflict = await fixture.Tokens.RunBatchAsync(fixture.Options, false);
        Check(conflict.CommittedCompleteLines == 0 && await fixture.CheckpointAsync() == checkpoint
            && fixture.Repo.ActiveTokens.Snapshot(null).Reason == "conflict"
            && fixture.Tracker.Capture() == fence
            && (await fixture.Repo.GetHistoryTokenFingerprintsAsync(path)).Count == 1,
            "Conflict left partial writes.");
        Check((await fixture.Quota.RunBatchAsync(fixture.Options, false)).CommittedCompleteLines > 0,
            "A blocked token source starved quota.");
    }

    private static async Task RootBoundaryAsync()
    {
        await using var fixture = new Fixture();
        var path = fixture.PathName;
        var prefix = Meta + "\n" + Line(10) + "\n"
            + JsonSerializer.Serialize(new { type = "response_item", payload = new string('b', 100000) });
        await fixture.SeedAsync(prefix);
        var blocked = await fixture.Tokens.RunBatchAsync(fixture.Options, false);
        Check(blocked.CommittedCompleteLines == 0 && fixture.Guarded == 0
            && fixture.Repo.ActiveTokens.Snapshot(null).Reason == "collector_not_at_eof",
            "C-1 was not LF.");
        await File.AppendAllTextAsync(path, "\n");
        await fixture.CollectorAsync(new FileInfo(path).Length);
        await using var writer = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        var caughtUp = await fixture.Tokens.RunBatchAsync(fixture.Options, false);
        Check(caughtUp.CommittedCompleteLines == 3, "Oversized non-token root did not resume after LF.");
        var lane = new ActiveHistoryLane();
        lane.Record(new FileInfo(path), new(1000, 994, "incomplete_tail", 6));
        Check(lane.Snapshot(null) is { ScannedPercent: 99.4, IncompleteTailBytes: 6, State: "paused" },
            "Scanned byte denominator is incorrect.");
    }

    private static async Task GrowingRaceAsync()
    {
        await using var fixture = new Fixture();
        var path = fixture.PathName;
        await fixture.SeedAsync(Meta + "\n" + Line(10) + "\n");
        var prefix = new FileInfo(path).Length;
        fixture.BeforePublish = () => File.AppendAllText(path, Line(20) + "\n");
        var first = await fixture.Tokens.RunBatchAsync(fixture.Options, false);
        fixture.BeforePublish = null;
        var checkpoint = await fixture.CheckpointAsync();
        Check(first.CommittedCompleteLines == 2 && checkpoint.ByteOffset == prefix
            && checkpoint.State == "paused" && checkpoint.FileLength > prefix, "L0 race lost or overread appended bytes.");
        var next = await fixture.Tokens.RunBatchAsync(fixture.Options, false);
        Check(next.CommittedCompleteLines == 1 && next.ExactSamplesWritten == 1, "Append not deferred exactly once.");
        const string head = "{\"type\":\"response_item\",\"payload\":\"";
        var payload = Encoding.UTF8.GetBytes(head + "\u4E2D\u6587\u6D4B\u8BD5\"}\r\n");
        var split = Encoding.UTF8.GetByteCount(head) + 1;
        Check(payload[split - 1] == 0xe4 && payload[split] == 0xb8, "Not inside a UTF-8 character.");
        var previous = await fixture.CheckpointAsync();
        await using (var writer = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
            await writer.WriteAsync(payload.AsMemory(0, split));
        fixture.Repo.NotifyActiveSource(path);
        var fragment = await fixture.Tokens.RunBatchAsync(fixture.Options, false);
        Check(fragment.CommittedCompleteLines == 0 && fragment.ParseErrors == 0
            && await fixture.CheckpointAsync() == previous, "Split UTF-8 was interpreted.");
        await using (var writer = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
            await writer.WriteAsync(payload.AsMemory(split));
        var resumed = await fixture.Tokens.RunBatchAsync(fixture.Options, false);
        Check(resumed.CommittedCompleteLines == 1 && resumed.ParseErrors == 0
            && (await fixture.CheckpointAsync()).ByteOffset == previous.ByteOffset + payload.Length,
            "UTF-8/CRLF continuation failed.");
    }

    private static async Task CasAndRestartAsync()
    {
        await using var fixture = new Fixture();
        var path = fixture.PathName;
        await fixture.SeedAsync(Meta + "\n" + Line(10) + "\n");
        var first = await fixture.Tokens.RunBatchAsync(fixture.Options, false);
        var previous = await fixture.CheckpointAsync();
        var marker = await fixture.Repo.GetSourceContinuityMarkerAsync("history", path);
        Check(first.CommittedCompleteLines > 0 && marker is not null, "No durable CAS anchor.");
        await File.AppendAllTextAsync(path, Line(20) + "\n");
        await fixture.CollectorAsync(new FileInfo(path).Length);
        var changed = previous with { State = "pending", CompletedAt = null, UpdatedAt = DateTimeOffset.UtcNow };
        fixture.BeforePublish = () => fixture.Repo.UpsertHistoryBackfillCheckpointAsync(changed).GetAwaiter().GetResult();
        var stale = await fixture.Tokens.RunBatchAsync(fixture.Options, false);
        Check(stale.CommittedCompleteLines == 0 && await fixture.CheckpointAsync() == changed
            && await fixture.Repo.GetSourceContinuityMarkerAsync("history", path) == marker
            && (await fixture.Repo.GetHistoryTokenFingerprintsAsync(path)).Count == 1, "Lost checkpoint CAS.");
        fixture.BeforePublish = null;
        var restarted = new TelemetryRepository(fixture.Database)
        {
            ActiveWriteConnectionOpened = fixture.GuardActiveWriter
        };
        var replay = new CodexHistoryBackfill(fixture.Parser, restarted);
        Check((await replay.RunBatchAsync(fixture.Options, false)).CommittedCompleteLines == 1,
            "Known cursor not restored during busy restart.");
        var committed = await fixture.CheckpointAsync();
        await File.WriteAllTextAsync(path, Meta + "\n" + Line(11) + "\n" + Line(20) + "\n");
        restarted.NotifyActiveSource(path);
        await replay.RunBatchAsync(fixture.Options, false);
        Check(await fixture.CheckpointAsync() == committed && restarted.ActiveTokens.Snapshot(null).Reason == "invalidated"
            && (await restarted.GetSourceContinuityMarkerAsync("history-invalidated", path))?.ByteOffset == committed.ByteOffset,
            "Same-length rewrite was accepted.");
    }

    private static async Task BusySequenceAsync()
    {
        await using var fixture = new Fixture();
        await fixture.SeedAsync(Meta + "\n" + Line(1) + "\n");
        await fixture.Repo.PromoteHistoryFingerprintV10Async(dropLegacyRows: false);
        var cold = Path.Combine(fixture.Root, "cold.jsonl");
        await File.WriteAllTextAsync(cold, Meta + "\n");
        File.SetLastWriteTimeUtc(cold, DateTime.UtcNow.AddHours(-1));
        for (var step = 1; step <= 30; step++)
        {
            // Simulate 30 ten-second event-time intervals without a five-minute sleep.
            var line = Line(step + 1, seconds: 10 * step);
            await File.AppendAllTextAsync(fixture.PathName, line + "\n");
            await fixture.CollectorAsync(new FileInfo(fixture.PathName).Length);
            fixture.Repo.NotifyActiveSource(fixture.PathName);
            var tokens = await fixture.Tokens.RunBatchAsync(fixture.Options, false);
            var quota = await fixture.Quota.RunBatchAsync(fixture.Options, false);
            Check(tokens.CommittedCompleteLines == (step == 1 ? 3 : 1)
                && quota.CommittedCompleteLines == tokens.CommittedCompleteLines,
                "Busy source failed to advance both independent tracks.");
        }
        Check(await fixture.Repo.GetHistoryBackfillCheckpointAsync(cold) is null
            && (await fixture.Repo.GetHistoryTokenFingerprintsAsync(fixture.PathName)).Count == 31,
            "Idle-only work ran or primary deltas were hidden.");
    }

    private static async Task ApiAsync()
    {
        await using var fixture = new Fixture();
        await fixture.SeedAsync(Meta + "\n" + Line(10) + "\n");
        var settings = new SettingsStore(Path.Combine(fixture.Root, "settings.json"));
        await settings.SaveAsync(settings.Current with { HistoryBackfillEnabled = true });
        await using var collector = new CodexCollector(new CodexCollectorOptions
        {
            SessionsRoot = fixture.Root, EnableFileSystemWatcher = false
        }, new TelemetryIngestor(fixture.Parser, fixture.Repo), fixture.Repo);
        await using var host = new LocalDashboardHost(fixture.Repo, collector, settings, new CodexProcessMonitor(),
            Directory.CreateDirectory(Path.Combine(fixture.Root, "web")).FullName);
        await host.StartAsync();
        using var http = new HttpClient { BaseAddress = host.BaseUri };
        const string url = "api/v1/backfill/active";
        Check((await http.GetAsync(url)).StatusCode == HttpStatusCode.Unauthorized, "Unauthenticated GET accepted.");
        var field = typeof(LocalDashboardHost).GetField("_accessToken", BindingFlags.Instance | BindingFlags.NonPublic)!;
        http.DefaultRequestHeaders.Add("X-TokenScope-Token", (string)field.GetValue(host)!);
        Check((await http.GetAsync(url + "?a=1&a=2")).StatusCode == HttpStatusCode.BadRequest,
            "Unknown query accepted.");
        async Task<JsonElement> ReadAsync()
        {
            using var response = await http.GetAsync(url);
            response.EnsureSuccessStatusCode();
            Check(response.Headers.CacheControl?.NoStore == true, "Cacheable active manifest.");
            return JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync());
        }
        var unknown = await ReadAsync();
        Check(unknown.GetProperty("schemaVersion").GetInt32() == 2 && unknown.EnumerateObject().Count() == 15
            && unknown.GetProperty("token").EnumerateObject().Count() == 14
            && unknown.GetProperty("quota").GetProperty("totalBytes").ValueKind == JsonValueKind.Null
            && unknown.GetProperty("coverage").GetString() == "unavailable", "Initial manifest shape.");
        await fixture.Tokens.RunBatchAsync(fixture.Options, false);
        await fixture.Quota.RunBatchAsync(fixture.Options, false);
        await fixture.Tokens.PublishActiveManifestAsync(null, default);
        var active = await ReadAsync();
        var seq = active.GetProperty("snapshotSeq").GetInt64();
        Check(active.GetProperty("coverage").GetString() == "complete"
            && active.GetProperty("token").GetProperty("scannedPercent").GetDouble() == 100
            && seq > unknown.GetProperty("snapshotSeq").GetInt64()
            && active.GetProperty("inputRevisions").GetProperty("backfill").GetInt64() > 0
            && (await ReadAsync()).GetProperty("snapshotSeq").GetInt64() == seq, "GET fence or cache.");
        var tracker = host._snapshotRevisions;
        var old = tracker.Capture();
        tracker.Advance(SnapshotSource.Codex, scopeChanged: true);
        Check(!tracker.TryPublish(url, old, (_, _) => throw new InvalidOperationException("Old epoch accepted."))
            && (await ReadAsync()).GetProperty("scopeEpoch").GetInt64() > old.ScopeEpoch,
            "Stale snapshot overwrote a newer epoch.");
    }
}
