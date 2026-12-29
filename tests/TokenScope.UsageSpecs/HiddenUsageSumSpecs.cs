using Microsoft.Data.Sqlite;
using TokenScope.Core.Domain;
using TokenScope.Core.Storage;

/// <summary>
/// The sum of the tasks that the list does not show is read without the model, tier and
/// compaction of each row. It has to be the sum of the very rows every other page counts.
/// </summary>
public static class HiddenUsageSumSpecs
{
    private const int Ledgers = 80;
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
    private static readonly string[] Models = ["gpt-a", "gpt-b"];

    // The query as it was: it joins the hidden sessions to the full usage rows.
    private static readonly string Before = $"""
        WITH hidden_sessions AS MATERIALIZED (
            SELECT sessions.provider, sessions.session_id, sessions.last_event_at,
                CASE attribution.activity_bucket WHEN 'archived' THEN 'archived' ELSE 'other' END AS activity_kind
            FROM sessions
            INNER JOIN session_attribution_read_model AS attribution
              ON attribution.provider = sessions.provider
             AND attribution.session_id = sessions.session_id
             AND attribution.quality_epoch = {TelemetryRepository.CurrentQualityEpoch}
             AND attribution.contract_version = '{ProjectIdentityResolver.AttributionReadModelContractVersion}'
            WHERE sessions.provider = 'codex'
              AND sessions.quality_epoch = {TelemetryRepository.CurrentQualityEpoch}
              AND attribution.activity_bucket <> 'visible'
        ),
        hidden_exact AS (
            SELECT hidden_sessions.activity_kind, COALESCE(SUM(samples.delta_total_tokens), 0) AS exact_tokens
            FROM hidden_sessions
            JOIN ({TelemetryRepository.BuildCodexUsageRowsSql()}) AS samples
              ON samples.provider = hidden_sessions.provider
             AND samples.session_id = hidden_sessions.session_id
            GROUP BY hidden_sessions.activity_kind
        )
        SELECT
            COALESCE((SELECT SUM(exact_tokens) FROM hidden_exact), 0),
            COALESCE((SELECT exact_tokens FROM hidden_exact WHERE activity_kind = 'archived'), 0),
            COALESCE((SELECT exact_tokens FROM hidden_exact WHERE activity_kind = 'other'), 0),
            (SELECT COUNT(*) FROM hidden_sessions WHERE activity_kind = 'archived'),
            (SELECT COUNT(*) FROM hidden_sessions WHERE activity_kind = 'other'),
            (SELECT MAX(last_event_at) FROM hidden_sessions);
        """;

    public static async Task RandomLedgersAsync()
    {
        var root = Directory.CreateTempSubdirectory("tokenscope-hidden-sum-");
        var path = Path.Combine(root.FullName, "usage.db");
        var repository = new TelemetryRepository(path);
        try
        {
            await repository.InitializeAsync();
            await using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
            await db.OpenAsync();
            await RunAsync(db, "PRAGMA synchronous=OFF;");
            await repository.EnsureResponseLedgerSchemaAsync(db, CancellationToken.None);
            await RunAsync(db, "CREATE TEMP TABLE reached (what TEXT PRIMARY KEY, n INTEGER NOT NULL);");
            for (var seed = 1; seed <= Ledgers; seed++)
            {
                await FillAsync(db, new Random(seed));
                SessionActivityAggregate before;
                await using (var command = db.CreateCommand())
                {
                    command.CommandText = Before;
                    await using var reader = await command.ExecuteReaderAsync();
                    await reader.ReadAsync();
                    before = new(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4),
                        reader.IsDBNull(5) ? null : DateTimeOffset.Parse(reader.GetString(5)));
                }
                // Once by the stored bucket of each session and once by its title and source: the same tasks are hidden.
                foreach (var stored in new[] { true, false })
                {
                    var after = await TelemetryRepository.ReadArchivedAndOtherActivityAsync(db, stored, CancellationToken.None);
                    Expect(after == before, $"Ledger {seed}, stored buckets {stored}: {after} instead of {before}.");
                }
                await CountCasesAsync(db);
            }

            var reached = new Dictionary<string, long>();
            await using (var command = db.CreateCommand())
            {
                command.CommandText = "SELECT what, n FROM reached ORDER BY what;";
                await using var reader = await command.ExecuteReaderAsync();
                while (await reader.ReadAsync()) reached[reader.GetString(0)] = reader.GetInt64(1);
            }
            Console.WriteLine($"{Ledgers} ledgers: " + string.Join(", ", reached.Select(static entry => $"{entry.Key} {entry.Value}")));
            Expect(TelemetryRepository.ActiveCodexUsageLedgerGeneration == 1 || reached.Count == 6 && reached.Values.All(static n => n >= 20), "The random ledgers do not contain every kind of row.");
        }
        finally
        {
            repository.ClearIdleConnectionPool();
            root.Delete(recursive: true);
        }
    }

    // How many rows of each kind the ledgers had in hidden tasks. Otherwise equal sums might only mean easy ledgers.
    private static Task CountCasesAsync(SqliteConnection db) => RunAsync(db, $"""
        WITH hidden AS (
            SELECT s.session_id, (SELECT MIN(first_record_at) FROM codex_response_ledger_sources AS rs
                                  WHERE rs.session_id = s.session_id AND rs.records_seen > 0) AS begins
            FROM sessions AS s INNER JOIN session_attribution_read_model AS a USING (provider, session_id)
            WHERE s.provider = 'codex' AND s.quality_epoch = {TelemetryRepository.CurrentQualityEpoch} AND a.activity_bucket <> 'visible'),
        used AS (
            SELECT u.origin, u.usage_key, u.observed_at, hidden.begins
            FROM ({TelemetryRepository.BuildCodexUsageRowsSql()}) AS u INNER JOIN hidden USING (session_id))
        INSERT INTO reached
            SELECT 'responses', COUNT(*) FROM used WHERE origin = 'response'
            UNION ALL SELECT 'samples without records', COUNT(*) FROM used WHERE origin <> 'response' AND begins IS NULL
            UNION ALL SELECT 'samples before records', COUNT(*) FROM used WHERE origin <> 'response' AND observed_at < begins
            UNION ALL SELECT 'counter-only samples', COUNT(*) FROM used WHERE origin <> 'response' AND observed_at >= begins
            UNION ALL SELECT 'samples left out', COUNT(*) FROM token_samples AS t INNER JOIN hidden USING (session_id)
                WHERE t.event_key NOT IN (SELECT usage_key FROM used)
            UNION ALL SELECT 'second variants', COUNT(*) FROM codex_response_ledger AS r INNER JOIN hidden USING (session_id)
                WHERE EXISTS (SELECT 1 FROM codex_response_ledger AS v WHERE v.issuer = r.issuer AND v.response_id = r.response_id
                              AND v.ledger_epoch = r.ledger_epoch AND v.content_fingerprint < r.content_fingerprint)
        ON CONFLICT(what) DO UPDATE SET n = n + excluded.n;
        """);

    private static async Task FillAsync(SqliteConnection db, Random random)
    {
        await using var transaction = (SqliteTransaction)await db.BeginTransactionAsync();
        foreach (var table in new[] { "sessions", "session_titles", "source_lifecycle", "session_attribution_read_model", "token_samples",
                     "codex_response_ledger", "codex_response_turn_contexts", "codex_response_compactions", "codex_response_token_pairs",
                     "codex_response_ledger_sources", "codex_model_events" })
            await RunAsync(db, $"DELETE FROM {table};", transaction);

        async Task Add(string table, params (string Name, object? Value)[] row)
        {
            await using var command = db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = $"INSERT INTO {table} ({string.Join(", ", row.Select(static c => c.Name))}) "
                + $"VALUES ({string.Join(", ", row.Select(static (_, n) => "$" + n))});";
            for (var n = 0; n < row.Length; n++) command.Parameters.AddWithValue("$" + n, row[n].Value ?? DBNull.Value);
            await command.ExecuteNonQueryAsync();
        }
        bool Chance(int percent) => random.Next(100) < percent;
        static string At(int second) => T0.AddSeconds(second).UtcDateTime.ToString("O");
        const int epoch = TelemetryRepository.CurrentQualityEpoch;

        var key = 0;
        var count = random.Next(1, 9);
        for (var n = 0; n < count; n++)
        {
            var session = $"task-{n}";
            var bucket = random.Next(3) switch { 0 => "visible", 1 => "archived", _ => "other" };
            var path = bucket == "archived" ? $"C:\\logs\\archived_sessions\\{session}.jsonl" : $"C:\\logs\\sessions\\{session}.jsonl";
            var (provider, quality) = Chance(6) ? ("claude", epoch) : Chance(6) ? ("codex", epoch - 1) : ("codex", epoch);
            if (!Chance(8)) // else only its usage is known
            {
                await Add("sessions", ("provider", provider), ("session_id", session), ("source_path", path),
                    ("last_event_at", At(random.Next(90))), ("coverage", "full"), ("provenance", "LocalExact"), ("quality_epoch", quality));
                if (bucket != "other")
                    await Add("session_titles", ("provider", provider), ("session_id", session), ("official_title", "Task"),
                        ("official_source", "codex_session_index"));
                if (bucket == "visible")
                    await Add("source_lifecycle", ("source_path", path), ("state", "present"));
                var columns = new List<(string, object?)>
                {
                    ("provider", provider), ("session_id", session), ("quality_epoch", quality),
                    ("contract_version", ProjectIdentityResolver.AttributionReadModelContractVersion),
                    ("unresolved_parent", 0), ("is_auxiliary", 0), ("source_scope", "unknown"), ("activity_bucket", bucket)
                };
                foreach (var name in new[] { "task_id", "task_key", "attribution_reason", "attribution_source", "attribution_confidence",
                             "session_visibility", "session_visibility_reason", "session_visibility_source", "session_visibility_confidence",
                             "task_visibility", "task_visibility_reason", "task_visibility_source", "task_visibility_confidence",
                             "source_scope_reason", "source_scope_source", "source_scope_confidence", "activity_reason", "activity_source",
                             "activity_confidence", "project_id", "canonical_project_name", "project_source", "project_confidence", "rebuilt_at" })
                    columns.Add((name, "x"));
                await Add("session_attribution_read_model", [.. columns]);
            }

            // One task: turns, responses with and without a counter, counters without a response, and rows that must not count.
            var records = random.Next(4) switch { 0 => int.MaxValue, 1 => random.Next(5, 40), _ => 0 };
            int second = 0, ordinal = 0, first = int.MaxValue;
            long input = 0, output = 0;
            var turn = $"{session}-turn-0";
            string[] files = [path, path + ".2"];
            async Task Sample(int at, long extraInput, long extraOutput, bool counts = true)
            {
                ordinal += Chance(6) ? 2 : 1;
                input += extraInput;
                output += extraOutput;
                key++;
                var kind = counts ? 0 : random.Next(1, 7);
                await Add("token_samples", ("event_key", $"key-{key}"), ("raw_event_key", kind == 1 ? " " : $"raw-{key}"),
                    ("logical_event_key", $"logical-{key}"), ("token_ordinal", kind == 2 ? null : ordinal),
                    ("semantic_fingerprint", kind == 3 ? null : $"print-{key}"),
                    ("provider", "codex"), ("session_id", session), ("observed_at", At(at)),
                    ("input_tokens", input), ("cached_input_tokens", 0), ("cache_write_input_tokens", 0), ("output_tokens", output),
                    ("reasoning_output_tokens", 0), ("total_tokens", input + output),
                    ("delta_input_tokens", extraInput), ("delta_cached_input_tokens", 0), ("delta_cache_write_input_tokens", 0),
                    ("delta_output_tokens", extraOutput), ("delta_reasoning_output_tokens", 0),
                    ("delta_total_tokens", kind == 4 ? null : extraInput + extraOutput),
                    ("is_baseline", kind == 5 ? 1 : 0), ("provenance", kind == 6 ? "Estimated" : "LocalExact"),
                    ("quality_epoch", counts || !Chance(20) ? epoch : epoch - 1));
            }
            async Task Response(string id, string print, int at, long i, long o, int ledger = TelemetryRepository.CodexResponseLedgerEpoch, string? owner = null)
            {
                await Add("codex_response_ledger", ("issuer", "openai"), ("response_id", id), ("content_fingerprint", print),
                    ("ledger_epoch", ledger), ("session_id", owner ?? session), ("turn_id", Chance(10) ? null : turn), ("observed_at", At(at)),
                    ("source_path", files[0]), ("source_line_offset", at), ("input_tokens", i), ("cached_input_tokens", 0),
                    ("cache_write_input_tokens", 0), ("output_tokens", o), ("reasoning_output_tokens", 0), ("total_tokens", i + o),
                    ("record_model", Chance(50) ? Models[random.Next(2)] : null), ("session_kind", "root"), ("inserted_at", At(at)));
            }
            for (var step = random.Next(4, 26); step > 0; step--)
            {
                second += random.Next(0, 4);
                long i = random.Next(0, 900), o = random.Next(0, 90);
                switch (random.Next(10))
                {
                    case 0 or 1:
                        turn = $"{session}-turn-{++key}";
                        await Add("codex_response_turn_contexts", ("turn_id", turn), ("session_id", session),
                            ("model", Chance(85) ? Models[random.Next(2)] : null), ("observed_at", At(second)),
                            ("source_path", files[Chance(85) ? 0 : 1]), ("source_ordinal", second * 10));
                        break;
                    case 2 or 3 or 4 when second >= records:
                        var id = $"response-{++key}";
                        first = Math.Min(first, second);
                        await Response(id, "m", second, i, o);
                        if (Chance(12)) await Response(id, Chance(50) ? "a" : "z", second, i + 7, o,
                            Chance(75) ? TelemetryRepository.CodexResponseLedgerEpoch : TelemetryRepository.CodexResponseLedgerEpoch + 1,
                            Chance(70) ? null : $"task-{random.Next(count)}");
                        if (Chance(8))
                            await Add("codex_response_compactions", ("issuer", "openai"), ("response_id", id), ("session_id", session),
                                ("marker_kind", "compacted"), ("source_path", files[0]));
                        if (Chance(80))
                        {
                            second += random.Next(0, 2);
                            await Add("codex_response_token_pairs", ("issuer", "openai"), ("response_id", id), ("session_id", session),
                                ("token_count_observed_at", At(second)), ("token_count_ordinal", second * 10 + 1), ("source_path", files[0]));
                            await Sample(second, i, o);
                        }
                        break;
                    case 5:
                        await Sample(second, i, o, counts: false);
                        break;
                    default:
                        await Sample(second, i, o);
                        break;
                }
            }
            if (first < int.MaxValue || Chance(30))
                await Add("codex_response_ledger_sources", ("source_path", files[0]), ("file_name", session), ("session_id", session),
                    ("session_kind", "root"), ("compressed", 0), ("byte_offset", 0), ("file_length", 0), ("last_write_utc", At(0)),
                    ("completed", 1), ("records_seen", Chance(85) ? 1 : 0), ("records_invalid", 0), ("records_foreign_thread", 0),
                    ("copied_prefix_lines_skipped", 0), ("turn_contexts_seen", 0), ("settings_seen", 0), ("compaction_markers", 0),
                    ("token_counts_paired", 0), ("oversized_lines_skipped", 0), ("owner_metadata_mismatch", 0),
                    ("first_record_at", first < int.MaxValue ? At(first) : null), ("updated_at", At(0)));
            if (first < int.MaxValue && Chance(30)) // another file of the task, which may begin earlier or have no record
                await Add("codex_response_ledger_sources", ("source_path", files[1]), ("file_name", session), ("session_id", session),
                    ("session_kind", "root"), ("compressed", 0), ("byte_offset", 0), ("file_length", 0), ("last_write_utc", At(0)),
                    ("completed", 1), ("records_seen", Chance(60) ? 1 : 0), ("records_invalid", 0), ("records_foreign_thread", 0),
                    ("copied_prefix_lines_skipped", 0), ("turn_contexts_seen", 0), ("settings_seen", 0), ("compaction_markers", 0),
                    ("token_counts_paired", 0), ("oversized_lines_skipped", 0), ("owner_metadata_mismatch", 0),
                    ("first_record_at", At(Math.Max(0, first + random.Next(-6, 7)))), ("updated_at", At(0)));
        }
        await transaction.CommitAsync();
    }

    private static async Task RunAsync(SqliteConnection db, string sql, SqliteTransaction? transaction = null)
    {
        await using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
