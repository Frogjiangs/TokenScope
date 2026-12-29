using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Collectors;
using TokenScope.Core.Domain;
using TokenScope.Core.History;
using TokenScope.Core.Hosting;
using TokenScope.Core.Ingestion;
using TokenScope.Core.IO;
using TokenScope.Core.Monitoring;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;

/// <summary>
/// "Read up to here" rows may wait and be stored together. What was read is still committed at once, so a power cut
/// at any moment must lead to exactly the ledgers of a service that stores each position immediately.
/// </summary>
internal static class SourceProgressSpecs
{
    private static readonly TimeSpan OnlyWhenAsked = TimeSpan.FromHours(1);
    private const string Root = "38000000-1111-7111-8111-000000000001", Child = "38000000-1111-7111-8111-000000000002",
        Fork = "38000000-1111-7111-8111-000000000003";
    /// <summary>Lanes that store their position with every read.</summary>
    private static readonly string[] AlwaysStored = [];

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    // By name, so that this file also builds, and fails, with a service whose positions cannot wait.
    private const BindingFlags Internal = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly PropertyInfo? Delay = typeof(TelemetryRepository).GetProperty("SourceProgressDelay", Internal);

    private static void SetDelay(TelemetryRepository repository, TimeSpan delay) =>
        (Delay ?? throw new InvalidOperationException("Every lane stores its position with every commit; it cannot wait."))
            .SetValue(repository, delay);

    private static Task StoreWaitingAsync(TelemetryRepository repository) =>
        (Task)typeof(TelemetryRepository).GetMethod("FlushSourceProgressAsync", Internal)!.Invoke(repository, [CancellationToken.None])!;

    // ---- the rollouts -------------------------------------------------------------------------------------------

    private static readonly DateTimeOffset At = DateTimeOffset.Parse("2026-12-20T08:00:00Z", CultureInfo.InvariantCulture);

    private static string Json(double seconds, string type, object payload) => JsonSerializer.Serialize(new
    {
        timestamp = At.AddSeconds(seconds).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture), type, payload
    }) + "\n";

    private static string Head(string id, string? parent) =>
        Json(0, "session_meta", parent is null
            ? new { id, cwd = @"C:\fixture", originator = "spec", cli_version = "1.0", source = (object)"vscode", model_provider = "openai" }
            : (object)new { id, session_id = parent, cwd = @"C:\fixture", originator = "spec", cli_version = "1.0", parent_thread_id = parent,
                thread_source = "subagent", model_provider = "openai",
                source = new { subagent = new { thread_spawn = new { parent_thread_id = parent, depth = 1, agent_nickname = "One", agent_role = "worker" } } } })
        + Json(0.1, "turn_context", new { turn_id = "turn-" + id, model = "gpt-6.3-astra", cwd = @"C:\fixture" });

    private static object Usage(long input, long count, long inherited = 0) => new
    {
        input_tokens = input * count + 1_000 * inherited, cached_input_tokens = 100 * (count + inherited), output_tokens = 10 * (count + inherited),
        reasoning_output_tokens = count + inherited, total_tokens = (input + 10) * count + 1_010 * inherited
    };

    private static string Response(string id, string? parent, int n, double seconds, int inherited = 0)
    {
        long input = parent is null ? 1_000 : 1_700;
        return Json(seconds, "response_item", new { type = "function_call", name = "exec_command", call_id = $"call-{id}-{n}", arguments = "{}" })
            + Json(seconds, "token_usage_record", new { thread_id = id, session_id = parent ?? id, turn_id = "turn-" + id, root_turn_id = "turn-" + id,
                response_id = $"resp_{id}_{n:D4}", model = "gpt-6.3-astra", usage = Usage(input, 1), turn_token_usage = Usage(input, n), thread_token_usage = Usage(input, n, inherited) })
            + Json(seconds + 0.001, "event_msg", new { type = "token_count",
                info = new { last_token_usage = Usage(input, 1), total_token_usage = Usage(input, n, inherited), model_context_window = 272000 },
                rate_limits = new { limit_id = "codex", primary = new { used_percent = 10.0 + n / 3, window_minutes = 10080, resets_at = 1798434900 },
                    credits = new { has_credits = true, unlimited = false, balance = (900 - n).ToString("F10", CultureInfo.InvariantCulture) }, plan_type = "pro" } });
    }

    /// <summary>What a response writes around its usage record: nothing that any ledger books.</summary>
    private static string Unbooked(int n, double seconds, int characters) =>
        Json(seconds, "response_item", new { type = "reasoning", id = $"rs_{n:D4}", summary = Array.Empty<object>(), encrypted_content = new string('x', characters) });

    private const int Responses = 8, HalfLine = 30;
    private static readonly string Message = Json(36, "event_msg", new { type = "agent_message", message = "half a line first" });

    /// <summary>What the files gain, one read after another. Nothing: the file has not changed for an hour.</summary>
    private static readonly (string Session, string Text)[][] Steps =
    [
        [(Root, Head(Root, null) + Response(Root, null, 1, 1))],
        [(Child, Head(Child, Root) + Response(Child, Root, 1, 2))],
        [(Root, Response(Root, null, 2, 20)), (Child, Response(Child, Root, 2, 22))],
        // The history lanes leave a sub-agent's file alone until it has been quiet once. A fork starts with a copy of
        // its parent, which arrives in two pieces here.
        [(Child, ""), (Fork, Json(25, "session_meta", new { id = Fork, session_id = Root, forked_from_id = Root, parent_thread_id = Root,
            cwd = @"C:\fixture", originator = "spec", cli_version = "1.0", model_provider = "openai" }) + Response(Root, null, 1, 25.1))],
        [(Fork, Response(Root, null, 2, 25.2))],
        [(Root, Response(Root, null, 3, 30)), (Child, Response(Child, Root, 3, 32)), (Fork, Response(Fork, Root, 1, 33, inherited: 2))],
        // Longer than the history lanes' line limit.
        [(Root, Json(34, "response_item", new { type = "function_call_output", call_id = "long", output = new string('x', 150_000) })),
            (Fork, Response(Fork, Root, 2, 35, inherited: 2))],
        [(Root, Message[..HalfLine])],
        [(Root, Message[HalfLine..])],
        [(Root, Unbooked(1, 37, 400))],
        [(Root, ""), (Child, ""), (Fork, "")]
    ];

    private static string RolloutPath(string sessions, string id) => Path.Combine(sessions, $"rollout-2026-12-20T08-00-00-{id}.jsonl");

    // ---- the five lanes, driven one step at a time -----------------------------------------------------------------

    private sealed class Lanes : IAsyncDisposable
    {
        public readonly TelemetryRepository Repository;
        private readonly CodexCollector _collector;
        private readonly CodexHistoryBackfill _history;
        private readonly CodexQuotaHistoryBackfill _quota;
        private readonly CodexResponseLedgerService _ledger;
        private readonly CodexRateLimitObservationCollector _observations;
        private readonly HistoryBackfillOptions _options;

        private Lanes(TelemetryRepository repository, string sessions)
        {
            var parser = new CodexEventParser();
            Repository = repository;
            _collector = new CodexCollector(new CodexCollectorOptions { SessionsRoot = sessions, EnableFileSystemWatcher = false },
                new TelemetryIngestor(parser, Repository), Repository);
            _history = new CodexHistoryBackfill(parser, Repository);
            _quota = new CodexQuotaHistoryBackfill(parser, Repository);
            _ledger = new CodexResponseLedgerService(Repository, [sessions]);
            _observations = new CodexRateLimitObservationCollector(Repository, new CodexRateLimitObservationCollectorOptions
            {
                Roots = [sessions], StartupDelay = TimeSpan.Zero
            });
            _options = new HistoryBackfillOptions
            {
                SessionsRoot = sessions, Enabled = true, OnlyWhenIdle = false, MinimumFileAge = TimeSpan.FromMinutes(10), MaxFilesPerBatch = 8,
                MaxLineBytes = 65_536, ReadChunkBytes = 131_072
            };
        }

        public static Task<Lanes> StartAsync(string database, string sessions, TimeSpan delay)
        {
            var repository = new TelemetryRepository(database);
            if (delay > TimeSpan.Zero) SetDelay(repository, delay);
            return StartAsync(repository, sessions);
        }

        public static async Task<Lanes> StartAsync(TelemetryRepository repository, string sessions)
        {
            var lanes = new Lanes(repository, sessions);
            await lanes.Repository.InitializeAsync();
            await lanes._collector.StartAsync();
            await lanes._collector.WarmIndexCompletion.WaitAsync(TimeSpan.FromSeconds(30));
            await lanes._collector.ColdIndexCompletion.WaitAsync(TimeSpan.FromSeconds(30));
            return lanes;
        }

        public Task AppendAsync(string text, string session = Root) =>
            File.AppendAllTextAsync(RolloutPath(_options.SessionsRoot, session), text);

        public async Task ApplyAsync((string Session, string Text)[] step)
        {
            foreach (var (session, text) in step)
                if (text.Length > 0) await AppendAsync(text, session);
                else File.SetLastWriteTimeUtc(RolloutPath(_options.SessionsRoot, session), DateTime.UtcNow.AddHours(-1));
        }

        /// <summary>The lanes in the order the App runs them, the history lanes in the turns its scheduler gives them.</summary>
        public (string Name, Func<Task> ReadAsync)[] All =>
        [
            ("collector", () => _collector.ReconcileAsync()),
            ("history", HistoryAsync),
            ("responses", () => _ledger.SweepOnceAsync()),
            ("observations", () => _observations.RunPassAsync())
        ];

        /// <summary>One look at the rollouts by every lane.</summary>
        public async Task ReadAsync()
        {
            foreach (var (_, read) in All) await read();
        }

        private async Task HistoryAsync()
        {
            // Match the app's startup order. A restarted lane may have an unfinished cursor but no new file notification.
            await _history.RestoreActiveSourcesAsync(_options, CancellationToken.None);
            for (var turn = 0; turn < 24 && _history.HasActiveWork; turn++) await HistoryTurnAsync(_options with { ActiveLane = true });
            for (var turn = 0; turn < 8 && await HistoryTurnAsync(_options with { ScheduledSweep = true }); turn++) ;
        }

        private async Task<bool> HistoryTurnAsync(HistoryBackfillOptions options)
        {
            var result = await _history.RunBatchAsync(options, true);
            await _quota.RunBatchAsync(options, true);
            return result.Status == HistoryBackfillBatchStatus.Progress;
        }

        public async ValueTask DisposeAsync()
        {
            try { await _collector.DisposeAsync(); }
            finally { await Repository.StopDerivedReadModelRefreshAsync(); }
        }
    }

    private static async Task WithFolderAsync(Func<string, Task> run)
    {
        var folder = Directory.CreateTempSubdirectory("tokenscope-positions-").FullName;
        try { await run(folder); }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(folder, recursive: true);
        }
    }

    // ---- what is compared ------------------------------------------------------------------------------------------

    private static readonly string[] Ledgers =
    [
        "token_samples", "quota_samples", "quota_sample_admissions", "tool_events", "messages", "sessions", "metering_anomalies",
        "codex_response_ledger", "codex_response_token_pairs", "codex_response_turn_contexts", "codex_response_compactions",
        "codex_rate_limit_observations", "codex_rate_limit_account_links", "codex_model_events", "codex_service_tier_events",
        "history_token_fingerprints", "history_fingerprint_v10_delta", "history_backfill_issues", "logical_token_conflicts"
    ];
    private static readonly string[] Positions =
    [
        "collector_checkpoints", "source_continuity_markers", "history_backfill_files", "codex_response_ledger_sources", "codex_rate_limit_scan_files"
    ];
    private static readonly string[] BookedOnce =
        ["token_samples", "codex_response_ledger", "codex_response_token_pairs", "codex_response_turn_contexts", "codex_rate_limit_observations"];
    // The clock, where the read began that met a long line, and a counter that only says how many rows one run found missing.
    private static readonly HashSet<string> Volatile = new(StringComparer.Ordinal)
    {
        "inserted_at", "ingested_at", "_ingested_ms", "updated_at", "recorded_at", "completed_at", "last_write_at", "last_write_utc",
        "history_backfill_issues.observed_at", "history_backfill_issues.byte_offset", "inserted_observations"
    };

    private static List<string> Dump(string database, IEnumerable<string> tables, bool exact = false)
    {
        using var connection = new SqliteConnection($"Data Source={database};Mode=ReadOnly;Pooling=False");
        connection.Open();
        var lines = new List<string>();
        foreach (var table in tables)
        {
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT * FROM {table}";
            using var reader = command.ExecuteReader();
            var rows = new List<string>();
            while (reader.Read())
            {
                var row = new StringBuilder(table);
                for (var i = 0; i < reader.FieldCount; i++)
                {
                    var name = reader.GetName(i);
                    if (!exact && (Volatile.Contains(name) || Volatile.Contains(table + "." + name))) continue;
                    var value = reader.IsDBNull(i) ? "" : reader.GetValue(i) is byte[] bytes ? Convert.ToHexString(bytes)
                        : Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture)!;
                    // Which file this is, and how far the lane for growing files got before the sweep took the file over.
                    if (!exact && table == "source_continuity_markers" && name is "fingerprint" or "byte_offset"
                        && reader.GetString(0).EndsWith("-identity", StringComparison.Ordinal)) value = "file";
                    row.Append('|').Append(name).Append('=').Append(value);
                }
                rows.Add(row.ToString());
            }
            rows.Sort(StringComparer.Ordinal);
            lines.AddRange(rows);
        }
        return lines;
    }

    /// <summary>Empty when both hold the same rows.</summary>
    private static string Difference(List<string> expected, List<string> actual, string moment)
    {
        static ILookup<string, string> ByTable(IEnumerable<string> rows) => rows.ToLookup(static row => row[..row.IndexOf('|')]);
        var (missing, extra) = (ByTable(expected.Except(actual)), ByTable(actual.Except(expected)));
        var tables = missing.Select(static rows => rows.Key).Union(extra.Select(static rows => rows.Key)).ToArray();
        return expected.Count == actual.Count && tables.Length == 0 ? "" : $"\n{moment}: {expected.Count} rows expected, {actual.Count} found."
            + string.Concat(tables.Select(table => $"\n  {table}: {missing[table].Count()} missing, {extra[table].Count()} extra"
                + string.Concat(missing[table].Take(1).Select(static row => "\n    missing " + row)) + string.Concat(extra[table].Take(1).Select(static row => "\n    extra   " + row))));
    }

    private static long Count(string database, string table)
    {
        using var connection = new SqliteConnection($"Data Source={database};Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM " + table;
        return (long)command.ExecuteScalar()!;
    }

    private static List<(string Lane, string Path, long Offset)> StoredOffsets(string database)
    {
        using var connection = new SqliteConnection($"Data Source={database};Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT 'collector', source_path, byte_offset FROM collector_checkpoints
            UNION ALL SELECT 'history', source_path, byte_offset FROM history_backfill_files
            UNION ALL SELECT scope || ' marker', source_path, byte_offset FROM source_continuity_markers
            UNION ALL SELECT 'responses', source_path, byte_offset FROM codex_response_ledger_sources
            UNION ALL SELECT 'observations', source_path, decoded_offset FROM codex_rate_limit_scan_files;
            """;
        using var reader = command.ExecuteReader();
        var result = new List<(string, string, long)>();
        while (reader.Read()) result.Add((reader.GetString(0), reader.GetString(1), reader.GetInt64(2)));
        return result;
    }

    /// <summary>
    /// The same appends, once with every position stored at once and once with all of them waiting. After each append
    /// the database files are copied as a power cut would leave them; each copy then reads the finished rollouts.
    /// </summary>
    public static async Task PowerCutAtAnyMomentAsync() => await WithFolderAsync(async folder =>
    {
        var sessions = Directory.CreateDirectory(Path.Combine(folder, "sessions")).FullName;
        var childFirst = Path.Combine(folder, "child-first.db");
        async Task<(List<List<string>> AfterCut, List<string> Stopped, long[] Written, List<List<(string Lane, string Path, long Offset)>> Stored)> RunAsync(string name, TimeSpan delay)
        {
            foreach (var file in Directory.GetFiles(sessions)) File.Delete(file);
            var home = Directory.CreateDirectory(Path.Combine(folder, name)).FullName;
            var database = Path.Combine(home, "live.db");
            var stored = new List<List<(string, string, long)>>();
            var written = new long[Steps.Length];
            await using (var lanes = await Lanes.StartAsync(database, sessions, delay))
            {
                using var open = WriteAheadLog.KeepOpen(database);
                for (var step = 0; step < Steps.Length; step++)
                {
                    await lanes.ApplyAsync(Steps[step]);
                    var before = WriteAheadLog.Length(database);
                    await lanes.ReadAsync();
                    written[step] = WriteAheadLog.Length(database) - before;
                    WriteAheadLog.CopyCut(database, Path.Combine(home, $"cut{step}.db"), WriteAheadLog.Length(database));
                    if (step == 5 && delay > TimeSpan.Zero)
                        WriteAheadLog.CopyCut(database, childFirst, WriteAheadLog.Length(database));
                    stored.Add(StoredOffsets(database));
                }
                WriteAheadLog.CopyCut(database, Path.Combine(home, "all.db"), WriteAheadLog.Length(database));
                await lanes.Repository.StopDerivedReadModelRefreshAsync();
            }
            SqliteConnection.ClearAllPools();
            var afterCut = new List<string>[Steps.Length];
            await Parallel.ForEachAsync(Enumerable.Range(0, Steps.Length), async (step, _) =>
            {
                var cut = Path.Combine(home, $"cut{step}.db");
                await using (var again = await Lanes.StartAsync(cut, sessions, TimeSpan.Zero)) await again.ReadAsync();
                afterCut[step] = Dump(cut, Ledgers.Concat(Positions));
            });
            SqliteConnection.ClearAllPools();
            return ([.. afterCut], Dump(database, Ledgers.Concat(Positions)), written, stored);
        }

        var atOnce = await RunAsync("at-once", TimeSpan.Zero);
        var waiting = await RunAsync("waiting", OnlyWhenAsked);
        // A restarted service books a little more than one that kept running (a sub-agent's tools), so each cut is
        // compared with a cut at the same moment.
        var differences = Difference(atOnce.Stopped, waiting.Stopped, "After an ordinary stop")
            + string.Concat(Enumerable.Range(0, Steps.Length).Select(step =>
                Difference(atOnce.AfterCut[step], waiting.AfterCut[step], $"After a power cut behind append {step}")));
        Expect(differences.Length == 0, differences);

        // The final step only ages the files. Equality must not mean that both
        // restarts deferred the fork because the parent was already at EOF.
        var forkSource = $"|source_path={RolloutPath(sessions, Fork)}|";
        var forkRows = atOnce.AfterCut[^2].Where(row => row.Contains(forkSource, StringComparison.Ordinal)).ToArray();
        Expect(forkRows.Any(row => row.StartsWith("history_backfill_files|", StringComparison.Ordinal)
                && row.Contains("|state=complete|", StringComparison.Ordinal) && row.Contains("|token_events=4|", StringComparison.Ordinal))
            && forkRows.Any(row => row.Contains("|kind=fork_prefix_deduplicated|", StringComparison.Ordinal))
            && !forkRows.Any(row => row.Contains("|kind=fork_parent_not_ready|", StringComparison.Ordinal)),
            "A timestamp-only change at the parent's EOF left the fork waiting after restart.");

        // The comparison above means nothing unless positions were really behind at those moments, in every lane.
        foreach (var lane in atOnce.Stored[^1].Select(static row => row.Lane).Distinct().Except(AlwaysStored))
            Expect(Enumerable.Range(0, Steps.Length).Any(step => waiting.Stored[step].Any(row => row.Lane == lane
                && atOnce.Stored[step].First(other => other.Lane == lane && other.Path == row.Path).Offset > row.Offset)), "No position ever waited: " + lane);
        Expect(waiting.Stored.Zip(atOnce.Stored).All(static pair => pair.First.All(row =>
            pair.Second.Any(other => other.Lane == row.Lane && other.Path == row.Path && other.Offset >= row.Offset))), "A stored position ran ahead.");
        // A copied beginning that was read and not booked: only the stored position says so.
        Expect(Enumerable.Range(0, Steps.Length).All(step => waiting.Stored[step].Where(static row => row.Lane.StartsWith("collector", StringComparison.Ordinal)
            && !row.Path.Contains(Root, StringComparison.Ordinal)).All(atOnce.Stored[step].Contains)), "The collector's position in a fork or a sub-agent's file waited.");

        // An ordinary append moves no stored position of its file, whatever happens in other files at the same time.
        // Only the row of the response ledger moves with the rows it booked: readers find new rows by it.
        static string OfRoot(IEnumerable<(string Lane, string Path, long Offset)> rows, bool booked) => string.Join(", ",
            rows.Where(row => row.Path.Contains(Root, StringComparison.Ordinal) && !AlwaysStored.Contains(row.Lane) && !(booked && row.Lane == "responses"))
                .Select(static row => $"{row.Lane} {row.Offset}").Order(StringComparer.Ordinal));
        for (var step = 1; step < Steps.Length; step++)
        {
            var text = string.Concat(Steps[step].Where(static part => part.Session == Root).Select(static part => part.Text));
            var booked = text.Contains("token_usage_record", StringComparison.Ordinal);
            if (!booked && !text.Contains("reasoning", StringComparison.Ordinal)) continue;
            Expect(OfRoot(atOnce.Stored[step], booked) != OfRoot(atOnce.Stored[step - 1], booked), $"Append {step} reached no lane.");
            Expect(OfRoot(waiting.Stored[step], booked) == OfRoot(waiting.Stored[step - 1], booked),
                $"Append {step} did not wait: {OfRoot(waiting.Stored[step - 1], booked)} became {OfRoot(waiting.Stored[step], booked)}.");
            Expect(waiting.Written[step] < atOnce.Written[step], $"Append {step} wrote {waiting.Written[step]} bytes, {atOnce.Written[step]} with positions stored at once.");
        }
        foreach (var ledger in new[] { "codex_response_ledger", "token_samples", "codex_rate_limit_observations" })
        {
            var rows = atOnce.Stopped.Where(row => row.StartsWith(ledger + "|", StringComparison.Ordinal)).ToArray();
            Expect(rows.Length >= Responses, $"The fixture itself booked {rows.Length} of {Responses} responses in {ledger}:"
                + string.Concat(rows.Select(static row => "\n    " + row[..Math.Min(620, row.Length)])));
        }

        // Compare every transaction with the same live ledger, including cuts before the first collector snapshot.
        static List<string> RootRows(List<string> rows) => rows.Where(static row => BookedOnce.Contains(row[..row.IndexOf('|')])
            && row.Contains(Root, StringComparison.Ordinal) && !row.Contains(Child, StringComparison.Ordinal) && !row.Contains(Fork, StringComparison.Ordinal)).ToList();
        var all = Path.Combine(folder, "waiting", "all.db");
        var rootRows = RootRows(atOnce.Stopped);
        Expect(BookedOnce.All(table => rootRows.Any(row => row.StartsWith(table + "|", StringComparison.Ordinal))), "The fixture has no rows to look for.");
        static string SecondRootToken(List<string> rows) => rows.Single(row => row.StartsWith("token_samples|", StringComparison.Ordinal)
            && row.Contains($"|session_id={Root}|", StringComparison.Ordinal) && row.Contains("|token_ordinal=1|", StringComparison.Ordinal));
        Expect(SecondRootToken(rootRows).Contains("|delta_total_tokens=1010|is_baseline=0|", StringComparison.Ordinal),
            "The live reference lost the first increment after the initial snapshot.");
        var transactions = WriteAheadLog.Frames(all, 0).Where(static frame => frame.Commit).Select(static frame => frame.End).ToArray();
        var liveRows = new List<string>[transactions.Length];
        var beforeSnapshot = new ConcurrentBag<(int Index, long End, bool Discovered)>();
        await Parallel.ForEachAsync(transactions.Select(static (end, index) => (Index: index, End: end)), async (moment, _) =>
        {
            var cut = Path.Combine(folder, $"transaction{moment.Index}.db");
            WriteAheadLog.CopyCut(all, cut, moment.End);
            var unobserved = Count(cut, "collector_checkpoints") == 0;
            if (unobserved)
            {
                Expect(Dump(cut, ["token_samples", "sessions", "history_backfill_files", "source_continuity_markers"]).Count == 0,
                    $"Transaction {moment.Index} published data without the first collector checkpoint.");
                var discovered = Dump(cut, ["source_lifecycle"]).Any(row =>
                    row.Contains($"|source_path={RolloutPath(sessions, Root)}|state=present|", StringComparison.Ordinal));
                beforeSnapshot.Add((moment.Index, moment.End, discovered));
            }
            await using (var again = await Lanes.StartAsync(cut, sessions, TimeSpan.Zero)) await again.ReadAsync();
            if (!unobserved) liveRows[moment.Index] = RootRows(Dump(cut, BookedOnce));
            else
            {
                // Discovery can commit source_lifecycle before the first snapshot. If the service stays down
                // until all appends finish, every pre-observation token is a baseline, just as on a fresh start.
                var cold = Path.Combine(folder, $"cold{moment.Index}.db");
                await using (var fresh = await Lanes.StartAsync(cold, sessions, TimeSpan.Zero)) await fresh.ReadAsync();
                var tables = Ledgers.Concat(Positions);
                var coldRows = Dump(cold, tables);
                Expect(SecondRootToken(coldRows).Contains("|delta_total_tokens=|is_baseline=1|", StringComparison.Ordinal),
                    "The cold reference charged a pre-observation increment.");
                var difference = Difference(coldRows, Dump(cut, tables), $"Cold start behind transaction {moment.Index}");
                Expect(difference.Length == 0, difference);
            }
        });
        Expect(beforeSnapshot.Any(moment => moment.Discovered), "No cut separated source discovery from the first collector snapshot.");
        await CheckChildFirstRecoveryAsync(childFirst, sessions);

        // All readers of the finished files are done. Restart each pre-snapshot cut at the original path with
        // only the first append visible, then deliver the remaining live appends in their original order.
        foreach (var moment in beforeSnapshot)
        {
            var cut = Path.Combine(folder, $"live{moment.Index}.db");
            WriteAheadLog.CopyCut(all, cut, moment.End);
            foreach (var file in Directory.GetFiles(sessions)) File.Delete(file);
            await File.WriteAllTextAsync(RolloutPath(sessions, Root), Steps[0].Single().Text);
            await using (var again = await Lanes.StartAsync(cut, sessions, TimeSpan.Zero))
            {
                await again.ReadAsync();
                foreach (var step in Steps.Skip(1))
                {
                    await again.ApplyAsync(step);
                    await again.ReadAsync();
                }
            }
            liveRows[moment.Index] = RootRows(Dump(cut, BookedOnce));
        }
        var lost = liveRows.Select((rows, index) => Difference(rootRows, rows, $"After a power cut behind transaction {index}"))
            .Where(static difference => difference.Length > 0).ToList();
        Expect(lost.Count == 0, $"{lost.Count} of {transactions.Length} cuts changed the ledger." + string.Concat(lost.Take(3)));
        Console.WriteLine($"MEASURE power cuts: {Steps.Length} behind appends, {transactions.Length} behind single transactions, every ledger row once");
    });

    // At step 5 the child has a trusted checkpoint (token 3), while the parent's third fingerprint
    // reached the WAL ahead of its checkpoint (token 2). Force child-first recovery regardless of mtime.
    private static async Task CheckChildFirstRecoveryAsync(string cut, string sessions)
    {
        var parent = RolloutPath(sessions, Root);
        var child = RolloutPath(sessions, Child);
        var options = new HistoryBackfillOptions { SessionsRoot = sessions, Enabled = true, ActiveLane = true };
        await File.AppendAllTextAsync(child, Response(Child, Root, 4, 40));
        foreach (var gap in new[] { true, false })
        {
            var database = gap ? cut + ".gap.db" : cut;
            if (gap) WriteAheadLog.CopyCut(cut, database, WriteAheadLog.Length(cut));
            var repository = new TelemetryRepository(database);
            await repository.InitializeAsync();
            try
            {
                var before = await repository.GetHistoryBackfillCheckpointAsync(child);
                var parentBefore = await repository.GetHistoryBackfillCheckpointAsync(parent);
                var parentFingerprints = await repository.GetHistoryTokenFingerprintsAsync(parent);
                Expect(before is { TokenEvents: 3, ExactSamples: > 0 }
                    && parentBefore is { TokenEvents: 2 }
                    && parentFingerprints.Count == 3,
                    $"The recovery fixture no longer has a parent fingerprint ahead of its checkpoint (gap={gap}, child={before?.TokenEvents}/{before?.ExactSamples}/{before?.State}, parent={parentBefore?.TokenEvents}/{parentBefore?.ByteOffset}/{parentBefore?.State}, parentFingerprints={parentFingerprints.Count}).");
                if (gap)
                {
                    using var connection = WriteAheadLog.KeepOpen(database);
                    using var command = connection.CreateCommand();
                    command.CommandText = "UPDATE history_token_fingerprints SET token_ordinal=3 WHERE source_path=$path AND token_ordinal=2";
                    command.Parameters.AddWithValue("$path", parent);
                    Expect(command.ExecuteNonQuery() == 1, "Could not introduce the parent fingerprint gap.");
                }
                bool ReportedGap() => Dump(database, ["history_backfill_issues"]).Any(row =>
                    row.Contains(child, StringComparison.Ordinal) && row.Contains("|kind=fork_parent_fingerprints_incomplete|", StringComparison.Ordinal));
                var history = new CodexHistoryBackfill(new CodexEventParser(), repository);
                repository.ActiveTokens.Queue(child);
                await history.RunBatchAsync(options, true);
                Expect(ReportedGap() == gap && await repository.GetHistoryBackfillCheckpointAsync(child) == before,
                    $"The child did not wait for its parent or misclassified the fingerprint sequence (gap={gap}).");
                if (gap) continue;
                for (var turn = 0; turn < 8 && repository.ActiveTokens.HasWork; turn++)
                    await history.RunBatchAsync(options, true);
                Expect(!ReportedGap() && await repository.GetHistoryBackfillCheckpointAsync(parent) is { TokenEvents: 3 }
                    && await repository.GetHistoryBackfillCheckpointAsync(child) is { TokenEvents: 4 },
                    "The parent and child did not resume after the parent checked its outstanding fingerprint.");

                // The next active append now has a prior identity and could otherwise wait.
                SetDelay(repository, OnlyWhenAsked);
                await File.AppendAllTextAsync(child, Response(Child, Root, 5, 50));
                repository.ActiveTokens.Queue(child);
                await history.RunBatchAsync(options, true);
                var disk = new TelemetryRepository(database);
                Expect(await disk.GetHistoryBackfillCheckpointAsync(child) is { TokenEvents: 5 }
                    && (await disk.GetHistoryTokenFingerprintsAsync(child)).Count == 5
                    && (await disk.GetSourceContinuityMarkerAsync("history", child))?.ByteOffset == new FileInfo(child).Length,
                    "A fork fingerprint was stored without the position required to restore its matcher.");
            }
            finally { await repository.StopDerivedReadModelRefreshAsync(); }
        }
    }

    /// <summary>A history position without its matching marker would be taken for a rewritten file and given up for good.</summary>
    public static async Task PositionsStayPairedAsync() => await WithFolderAsync(async folder =>
    {
        var sessions = Directory.CreateDirectory(Path.Combine(folder, "sessions")).FullName;
        var database = Path.Combine(folder, "live.db");
        var path = RolloutPath(sessions, Root);
        await using var lanes = await Lanes.StartAsync(database, sessions, OnlyWhenAsked);
        void Execute(string sql)
        {
            using var connection = new SqliteConnection($"Data Source={database};Pooling=False");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }
        long Stored(string lane) => StoredOffsets(database).Single(row => row.Lane == lane && row.Path == path).Offset;
        long length = 0, marked = 0;
        foreach (var n in new[] { 1, 2, 3 })
        {
            await lanes.AppendAsync((n == 1 ? Head(Root, null) : "") + Response(Root, null, n, n * 10));
            await lanes.ReadAsync();
            // The compact copy of this file's fingerprints counts as finished: the next append marks it outdated, once.
            if (n == 1) Execute("UPDATE history_fingerprint_v10_sources SET state='clean'");
            if (n == 2) marked = Stored("history-v10-shadow-dirty marker");
            length = new FileInfo(path).Length;
        }
        Expect(marked > 0 && Stored("history-v10-shadow-dirty marker") == marked, "A marker of which only the presence counts was written again.");
        var seen = (await lanes.Repository.GetHistoryBackfillCheckpointAsync(path))!;
        Expect(seen.ByteOffset == length && (await lanes.Repository.GetHistoryBackfillCheckpointsAsync())[path] == seen
            && (await lanes.Repository.GetSourceContinuityMarkerAsync("history", path))!.ByteOffset == length
            && (await lanes.Repository.GetCheckpointAsync(path))!.ByteOffset == length, "A reader did not see the waiting position.");
        Expect(Stored("history") < length && Stored("history") == Stored("history marker"), "The stored pair is torn or did not wait.");

        // One row of the pair is stored directly, as the sweep does when a file grew after completion.
        await lanes.Repository.UpsertHistoryBackfillCheckpointAsync(seen with { State = "pending", PendingReason = "source_grew_after_complete" });
        Expect(Stored("history") == length && Stored("history marker") == length && Stored("collector") == length,
            "Storing one row of a source left its other rows behind.");
        Expect((await lanes.Repository.GetHistoryBackfillCheckpointAsync(path))!.State == "pending", "The directly stored state was hidden.");

        // Something outside changes a stored row while a newer position waits: the database wins, whole.
        await lanes.AppendAsync(Response(Root, null, 4, 40));
        await lanes.ReadAsync();
        await lanes.AppendAsync(Response(Root, null, 5, 50));
        await lanes.ReadAsync();
        Expect(Stored("collector") < new FileInfo(path).Length, "The collector's position did not wait.");
        Execute("UPDATE collector_checkpoints SET pending_reason='startup_cold_replay_deferred'");
        await StoreWaitingAsync(lanes.Repository);
        Expect((await lanes.Repository.GetCheckpointAsync(path))!.PendingReason == "startup_cold_replay_deferred"
            && Stored("collector") == Stored("collector marker") && Stored("collector") < new FileInfo(path).Length,
            "A waiting position overwrote a row that had been changed underneath it.");
        Expect(Stored("history") == new FileInfo(path).Length && Stored("history marker") == Stored("history"), "The other lanes' positions were not stored.");
    });

    public static async Task RollbacksKeepWaitingPositionsAsync() => await WithFolderAsync(async folder =>
    {
        var database = Path.Combine(folder, "progress.db");
        var path = RolloutPath(folder, Root);
        var revisions = new SnapshotRevisionTracker();
        var repository = new TelemetryRepository(database, revisions);
        var disk = new TelemetryRepository(database);
        SetDelay(repository, OnlyWhenAsked);
        await repository.InitializeAsync(runAccountingQualityDiagnostic: false);
        await repository.RestoreActiveSourcesAsync(repository.ActiveTokens, new HistoryBackfillOptions { SessionsRoot = folder }, default);
        await File.WriteAllTextAsync(path, "{}\n{}\n");
        await repository.RefreshSourceLifecycleAsync("codex", [path], true, At);
        await using var source = new ActivePrefixRead(path);
        var first = new HistoryBackfillCheckpoint(path, 3, source.Length, At, "paused", "budget_paused", Root,
            null, true, 0, 0, 0, 0, At, null, NextTokenOrdinal: 0);
        var next = first with { ByteOffset = source.Length, State = "complete", PendingReason = null, CompletedAt = At };
        var before = new SourceContinuityMarker("history", path, first.ByteOffset,
            await SourceContinuityFingerprint.ComputeAsync(path, first.ByteOffset), At);
        var current = before with { ByteOffset = source.Length, Fingerprint = await SourceContinuityFingerprint.ComputeAsync(path, source.Length) };
        var quotaBefore = before with { Scope = "quota-history" };
        var quota = current with { Scope = "quota-history" };

        async Task CheckAsync(TelemetryRepository reader, HistoryBackfillCheckpoint checkpoint, SourceContinuityMarker marker, string when)
        {
            Expect(await reader.GetHistoryBackfillCheckpointAsync(path) == checkpoint, $"History checkpoint changed {when}.");
            foreach (var scope in new[] { "history", "quota-history" })
            {
                var identity = marker with { Scope = scope + "-active-identity", Fingerprint = source.Identity };
                Expect(await reader.GetSourceContinuityMarkerAsync(scope, path) == (marker with { Scope = scope })
                    && await reader.GetSourceContinuityMarkerAsync(identity.Scope, path) == identity,
                    $"The {scope} marker and identity did not stay together {when}.");
            }
        }

        try
        {
            await repository.PublishActiveHistoryAsync(null, null, null, first, before, source, [], [], [], null, false, false, default);
            await repository.PublishQuotaHistoryChunkAsync([], quotaBefore, null, false, false, default, source);
            await repository.PublishActiveHistoryAsync(first, before, null, next, current, source, [], [], [], null, false, false, default);
            await repository.PublishQuotaHistoryChunkAsync([], quota, quotaBefore, false, false, default, source);
            var revision = revisions.Capture();
            async Task StillWaitingAsync(string when)
            {
                await CheckAsync(repository, next, current, "in memory " + when);
                await CheckAsync(disk, first, before, "on disk " + when);
                Expect(revisions.Capture() == revision, $"An uncommitted change advanced the revision {when}.");
            }
            await StillWaitingAsync("before publication");
            await repository.UpsertSourceContinuityMarkerAsync(current);
            await repository.UpsertSourceContinuityMarkerAsync(quota);
            await StillWaitingAsync("after equal markers returned early");

            try
            {
                await repository.PublishQuotaHistoryChunkAsync([], quota, quotaBefore, false, false, default);
                throw new InvalidOperationException("A stale quota boundary was accepted.");
            }
            catch (InvalidOperationException e) when (e.Message.Contains("quota history boundary", StringComparison.Ordinal)) { }
            await StillWaitingAsync("after a stale quota boundary");

            var candidate = new HistoryByteZeroRootCandidate(path, Root, source.Length, At, current.Fingerprint);
            try
            {
                await repository.PublishActiveHistoryAsync(next, current, candidate, next, current, source, [], [], [], null, false, false, default);
                throw new InvalidOperationException("An ineligible root was accepted.");
            }
            catch (HistoryCandidateChangedException) { }
            await StillWaitingAsync("after a rejected root candidate");

            // Refuse only the final marker, after all five waiting rows have been written in this transaction.
            using var connection = WriteAheadLog.KeepOpen(database);
            using var trigger = connection.CreateCommand();
            trigger.CommandText = """
                CREATE TRIGGER refuse_marker BEFORE INSERT ON source_continuity_markers
                WHEN NEW.fingerprint = 'spec-refuse' BEGIN SELECT RAISE(ABORT, 'spec-refuse'); END;
                """;
            trigger.ExecuteNonQuery();
            var refused = current with { Fingerprint = "spec-refuse" };
            async Task RejectAsync(Func<Task> write)
            {
                try { await write(); }
                catch (SqliteException e) when (e.SqliteErrorCode == 19 && e.Message.Contains("spec-refuse", StringComparison.Ordinal)) { return; }
                throw new InvalidOperationException("The final marker was not rejected.");
            }
            await RejectAsync(() => repository.UpsertSourceContinuityMarkerAsync(refused));
            await StillWaitingAsync("after marker rollback");
            await RejectAsync(() => repository.PublishHistoryChunkAsync([], [], null, next, refused));
            await StillWaitingAsync("after history chunk rollback");
        }
        finally
        {
            await repository.StopDerivedReadModelRefreshAsync();
        }
        await CheckAsync(disk, next, current, "after the final flush");
    });

    public static async Task WritersWaitForAnnouncementAsync() => await WithFolderAsync(async folder =>
    {
        var path = RolloutPath(folder, Root);
        var repository = new TelemetryRepository(Path.Combine(folder, "barrier.db"));
        SetDelay(repository, OnlyWhenAsked);
        await repository.InitializeAsync(runAccountingQualityDiagnostic: false);
        var old = new SourceContinuityMarker("history", path, 3, "old", At);
        var current = old with { ByteOffset = 6, Fingerprint = "current" };
        await repository.UpsertSourceContinuityMarkerAsync(old);

        // Pause the first writer after SQLite has released its lock but before Hold announces the new marker.
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var commit = typeof(TelemetryRepository).GetMethod("CommitWithPositionAsync", Internal)!;
        var pending = (Task)commit.Invoke(repository, [(Func<Task>)(() => resume.Task), "history", path,
            new (string, object, object)[] { ("history", old, current) }])!;
        try
        {
            var invalidate = repository.InvalidateActiveSourceAsync("history", path, old.ByteOffset, old, default);
            resume.SetResult();
            await Task.WhenAll(pending, invalidate);
            Expect(await repository.GetSourceContinuityMarkerAsync("history-invalidated", path) is null
                && await repository.GetSourceContinuityMarkerAsync("history", path) == current,
                "A writer invalidated an obsolete position before the preceding commit was announced.");
        }
        finally
        {
            resume.TrySetResult();
            await pending;
            await repository.StopDerivedReadModelRefreshAsync();
        }
    });

    /// <summary>Nothing more arrives after the last read. The positions still reach the database by themselves.</summary>
    public static async Task QuietSourcesAreStoredInTimeAsync() => await WithFolderAsync(async folder =>
    {
        var sessions = Directory.CreateDirectory(Path.Combine(folder, "sessions")).FullName;
        var database = Path.Combine(folder, "live.db");
        var path = RolloutPath(sessions, Root);
        await using var lanes = await Lanes.StartAsync(database, sessions, TimeSpan.FromMilliseconds(700));
        await lanes.AppendAsync(Head(Root, null) + Response(Root, null, 1, 10));
        await lanes.ReadAsync();
        await lanes.AppendAsync(Response(Root, null, 2, 20) + Unbooked(2, 21, 400));
        await lanes.ReadAsync();
        var length = new FileInfo(path).Length;
        var limit = DateTime.UtcNow.AddSeconds(20);
        while (StoredOffsets(database).Any(row => row.Offset != length))
        {
            Expect(DateTime.UtcNow < limit, "Positions of a quiet source were never stored: "
                + string.Join(", ", StoredOffsets(database).Where(row => row.Offset != length).Select(static row => row.Lane)));
            await Task.Delay(50);
        }
        // The commit is visible a moment before the list of waiting rows is cleared.
        var waiting = typeof(TelemetryRepository).GetProperty("WaitingSourcePositions", Internal)!;
        while ((int)waiting.GetValue(lanes.Repository)! != 0)
        {
            Expect(DateTime.UtcNow < limit, "Stored positions are still listed as waiting.");
            await Task.Delay(50);
        }
    });

    /// <summary>
    /// With the settings of the running service, one response after another: its rows are in the ledger as soon as the
    /// lane that read them returns. Appends that book nothing leave buffered positions unchanged on disk.
    /// </summary>
    public static async Task NewRowsAreNeverLateAsync() => await WithFolderAsync(async folder =>
    {
        const int responses = 40;
        var sessions = Directory.CreateDirectory(Path.Combine(folder, "sessions")).FullName;
        var database = Path.Combine(folder, "live.db");
        var path = RolloutPath(sessions, Root);
        using var coordinator = new BackgroundMaintenanceCoordinator(new RuntimeOperationMetrics());
        var repository = new TelemetryRepository(database, maintenanceCoordinator: coordinator);
        if (Delay is not null)
        {
            Expect((TimeSpan)Delay.GetValue(repository)! == TimeSpan.FromSeconds(30)
                && (TimeSpan)Delay.GetValue(new TelemetryRepository(Path.Combine(folder, "tool.db")))! == TimeSpan.Zero,
                "The service holds positions for 30 seconds at most, a one-time tool not at all.");
            // On a slow machine the timed write would fall into the count of whichever lane is reading then.
            SetDelay(repository, OnlyWhenAsked);
        }
        await using var lanes = await Lanes.StartAsync(repository, sessions);
        using var open = WriteAheadLog.KeepOpen(database);
        await lanes.AppendAsync(Head(Root, null) + Response(Root, null, 1, 1));
        await lanes.ReadAsync();
        await lanes.AppendAsync(Response(Root, null, 2, 2));
        await lanes.ReadAsync();

        var ledgerOf = new Dictionary<string, string>
        {
            ["collector"] = "token_samples", ["responses"] = "codex_response_ledger", ["observations"] = "codex_rate_limit_observations"
        };
        var known = ledgerOf.ToDictionary(static pair => pair.Key, pair => Count(database, pair.Value));
        var (booked, unbooked) = (new Dictionary<string, WriteAheadLog.Written>(), new Dictionary<string, WriteAheadLog.Written>());
        // Diagnostics and service-tier scans may still commit. Compare the position rows themselves, including timestamps.
        var buffered = Positions.Where(table => table != "codex_rate_limit_scan_files" || !AlwaysStored.Contains("observations")).ToArray();
        string? firstChange = null;
        async Task AppendAsync(string text, Dictionary<string, WriteAheadLog.Written> written, int expected)
        {
            var before = written == unbooked ? Dump(database, buffered, exact: true) : null;
            await lanes.AppendAsync(text);
            // Reasoning alone does not signal session activity. Give both active readers the append
            // so this measures storing their positions even when the read books nothing.
            if (written == unbooked) repository.NotifyActiveSource(path);
            foreach (var (lane, read) in lanes.All)
            {
                var from = WriteAheadLog.Length(database);
                await read();
                written[lane] = written.GetValueOrDefault(lane) + WriteAheadLog.Since(database, from);
                if (before is not null && firstChange is null)
                {
                    var after = Dump(database, buffered, exact: true);
                    if (!before.SequenceEqual(after)) firstChange = Difference(before, after, $"Unbooked append in {lane} after {expected} responses");
                }
                if (ledgerOf.TryGetValue(lane, out var ledger))
                    Expect(Count(database, ledger) == known[lane] + expected, $"The {lane} lane returned before {ledger} held its new row.");
                // The forecast finds new responses by the time on their source's row.
                if (lane == "responses" && written == booked)
                    Expect(StoredOffsets(database).Single(static row => row.Lane == "responses").Offset == new FileInfo(path).Length,
                        "A new response is in the ledger, but the row that announces it to the forecast is not.");
            }
        }
        for (var n = 0; n < responses; n++)
        {
            await AppendAsync(Unbooked(n * 2 + 10, 10 + n, 1_500), unbooked, n);
            await AppendAsync(Response(Root, null, n + 3, 10.3 + n), booked, n + 1);
            await AppendAsync(Unbooked(n * 2 + 11, 10.6 + n, 2_500), unbooked, n + 1);
        }

        static WriteAheadLog.Written Sum(Dictionary<string, WriteAheadLog.Written> written) =>
            written.Values.Aggregate(default(WriteAheadLog.Written), static (sum, item) => sum + item);
        Console.WriteLine($"MEASURE response, all lanes: {(Sum(booked) + Sum(unbooked)).Per(responses)} per response");
        foreach (var lane in booked.Keys)
            Console.WriteLine($"MEASURE response, {lane}: with its usage record {booked[lane].Per(responses)}; around it {unbooked[lane].Per(responses)}");
        Expect(firstChange is null, $"An append that booked nothing changed a stored position. {firstChange}");

        var length = new FileInfo(path).Length;
        Expect((await repository.GetHistoryBackfillCheckpointAsync(path))?.ByteOffset == length,
            $"The history reader had not reached {length} before shutdown.");
        foreach (var scope in new[] { "history", "history-active-identity", "quota-history", "quota-history-active-identity" })
            Expect((await repository.GetSourceContinuityMarkerAsync(scope, path))?.ByteOffset == length,
                $"The {scope} marker had not reached {length} before shutdown.");
        Expect(StoredOffsets(database).Any(row => row.Offset < length), "No position waited, so the stop below proves nothing.");
        var writer = (Task)typeof(TelemetryRepository).GetField("_progressWriteTask", Internal)!.GetValue(repository)!;
        Expect(!writer.IsCompleted, "No delayed writer was active at shutdown.");
        await repository.StopDerivedReadModelRefreshAsync();
        Expect(writer.IsCompletedSuccessfully, "The delayed writer outlived the repository stop.");
        var behind = StoredOffsets(database).Where(row => row.Offset != length).Select(static row => $"{row.Lane} {row.Offset}").ToArray();
        Expect(behind.Length == 0, $"An orderly stop left positions behind {length}: {string.Join(", ", behind)}.");
    });
}
