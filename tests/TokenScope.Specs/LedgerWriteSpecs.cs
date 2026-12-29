using System.Buffers.Binary;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.ClaudeCode;
using TokenScope.Core.Collectors;
using TokenScope.Core.Parsing;
using TokenScope.Core.Reliability;
using TokenScope.Core.Storage;

/// <summary>What reached a write-ahead log. Each transaction that wrote anything ends with exactly one commit frame.</summary>
internal static class WriteAheadLog
{
    internal readonly record struct Written(int Commits, int Pages, long Bytes)
    {
        public static Written operator +(Written a, Written b) => new(a.Commits + b.Commits, a.Pages + b.Pages, a.Bytes + b.Bytes);

        public string Per(int count) => string.Create(CultureInfo.InvariantCulture,
            $"{(double)Commits / count:F2} commits, {(double)Pages / count:F1} pages, {Bytes / 1024.0 / count:F1} KB");
    }

    public static long Length(string database) => new FileInfo(database + "-wal").Length;

    public static Written Since(string database, long from)
    {
        var written = default(Written);
        foreach (var (start, end, commit) in Frames(database, from)) written += new Written(commit ? 1 : 0, 1, end - start);
        return written;
    }

    public static List<(long Start, long End, bool Commit)> Frames(string database, long from)
    {
        var log = Read(database + "-wal");
        var size = 24 + BinaryPrimitives.ReadInt32BigEndian(log.AsSpan(8));
        var frames = new List<(long, long, bool)>();
        for (var at = (int)Math.Max(32, from); at + size <= log.Length; at += size)
        {
            // Other salts belong to an older round of the log.
            if (!log.AsSpan(at + 8, 8).SequenceEqual(log.AsSpan(16, 8))) break;
            frames.Add((at, at + size, BinaryPrimitives.ReadInt32BigEndian(log.AsSpan(at + 4)) != 0));
        }
        return frames;
    }

    /// <summary>The files a power cut would leave when only the first <paramref name="length"/> bytes of the log had arrived.</summary>
    public static void CopyCut(string database, string cut, long length)
    {
        File.WriteAllBytes(cut, Read(database));
        File.WriteAllBytes(cut + "-wal", Read(database + "-wal")[..(int)length]);
    }

    /// <summary>The log is folded into the database when the last connection closes. This one keeps it in place.</summary>
    public static SqliteConnection KeepOpen(string database)
    {
        var connection = new SqliteConnection($"Data Source={database};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM sqlite_master";
        command.ExecuteScalar();
        return connection;
    }

    private static byte[] Read(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var bytes = new byte[file.Length];
        file.ReadExactly(bytes);
        return bytes;
    }
}

/// <summary>One quota poll is one transaction, the ledgers flush every commit, and the runtime journal does not.</summary>
internal static class LedgerWriteSpecs
{
    private const long Normal = 1, Full = 2, CheckpointPages = 8192;
    private static readonly DateTimeOffset At = new(2026, 12, 20, 8, 0, 0, TimeSpan.Zero);

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static async Task InFolderAsync(Func<string, Task> run)
    {
        var folder = Directory.CreateTempSubdirectory("tokenscope-ledger-writes-").FullName;
        try { await run(folder); }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(folder, recursive: true);
        }
    }

    private static object? Run(string database, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={database};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    // ---- one quota poll --------------------------------------------------------------------------------------------

    private static CodexQuotaFetchResult Poll(int n, char? scope)
    {
        var at = At.AddMinutes(n);
        var reset = At.AddHours(4).ToUnixTimeSeconds();
        var primary = new { usedPercent = 10 + n, windowDurationMins = 300, resetsAt = reset };
        var json = JsonSerializer.Serialize(new
        {
            accountId = "fixture-A",
            rateLimitsByLimitId = new { codex = new { planType = "pro", primary,
                secondary = new { usedPercent = 5 + n, windowDurationMins = 10080, resetsAt = reset + 86400 } } },
            rateLimits = new { limitId = "premium", planType = "pro", primary }
        });
        var native = CodexRateLimitObservationExtractor.ExtractFromAppServerResult(json, at, at);
        Expect(native.Observations.Count > 0 && native.AccountLinks.Count > 0, "The fixture poll holds no observation or no account link.");
        return CodexAppServerQuotaClient.ParseRateLimitsResult(json, at) with
        {
            AccountScopeHash = scope is char letter ? new string(letter, 64) : null,
            AccountScopeProvenance = scope is null ? null : TelemetryRepository.AccountReadEmailScopeSourceV12,
            RateLimitObservations = native.Observations, RateLimitAccountLinks = native.AccountLinks
        };
    }

    private static Task CollectAsync(TelemetryRepository repository, CodexQuotaFetchResult poll) =>
        new CodexQuotaCollector(repository, _ => Task.FromResult(poll)).CollectOnceAsync();

    private static async Task<TelemetryRepository> OpenAsync(string database)
    {
        var repository = new TelemetryRepository(database);
        await repository.InitializeAsync(runAccountingQualityDiagnostic: false);
        return repository;
    }

    /// <summary>The four parts of a poll. The diagnostic says when the last one succeeded.</summary>
    private static (long Samples, long Decided, long Observations, long Links, string Diagnostic) PollRows(string database)
    {
        long Count(string table) => (long)Run(database, "SELECT count(*) FROM " + table)!;
        return (Count("quota_samples"), Count("quota_sample_admissions"), Count("codex_rate_limit_observations"),
            Count("codex_rate_limit_account_links"), Run(database,
                "SELECT last_success_at FROM source_diagnostics WHERE source_id='codex-app-server-quota'") as string ?? "none");
    }

    public static async Task PollIsOneTransactionAsync() => await InFolderAsync(async folder =>
    {
        const int polls = 10;
        var failures = "";
        foreach (var scope in new char?[] { 'a', null })
        {
            var database = Path.Combine(folder, $"poll-{(scope is null ? "unscoped" : "scoped")}.db");
            var repository = await OpenAsync(database);
            using var open = WriteAheadLog.KeepOpen(database);
            // The first poll also creates the observation tables.
            await CollectAsync(repository, Poll(0, scope));
            var first = PollRows(database);
            var from = WriteAheadLog.Length(database);
            for (var n = 1; n <= polls; n++)
            {
                await CollectAsync(repository, Poll(n, scope));
                var rows = PollRows(database);
                Expect(rows.Samples == first.Samples * (n + 1) && rows.Decided == first.Decided * (n + 1)
                    && rows.Observations == first.Observations * (n + 1) && rows.Links == first.Links * (n + 1)
                    && rows.Diagnostic.StartsWith(At.AddMinutes(n).ToString("yyyy-MM-dd'T'HH:mm", CultureInfo.InvariantCulture), StringComparison.Ordinal),
                    $"Poll {n} is not in the ledger when it returns: {rows}.");
            }
            var written = WriteAheadLog.Since(database, from);
            Console.WriteLine($"MEASURE quota poll, {(scope is null ? "account unknown" : "account known")}: {written.Per(polls)} per poll");
            if (written.Commits != polls)
                failures += $"\n{polls} polls with {(scope is null ? "an unknown" : "a known")} account made {written.Commits} transactions.";
        }
        Expect(failures.Length == 0, failures);
    });

    /// <summary>The log is cut behind every page of a poll, and in the middle of one. Then the service starts again.</summary>
    public static async Task PollSurvivesAPowerCutWholeAsync() => await InFolderAsync(async folder =>
    {
        var database = Path.Combine(folder, "live.db");
        var repository = await OpenAsync(database);
        using var open = WriteAheadLog.KeepOpen(database);
        await CollectAsync(repository, Poll(0, 'a'));
        await CollectAsync(repository, Poll(1, 'a'));
        var (before, from) = (PollRows(database), WriteAheadLog.Length(database));
        await CollectAsync(repository, Poll(2, 'a'));
        var after = PollRows(database);
        Expect(after.Samples > before.Samples && after.Decided > before.Decided && after.Observations > before.Observations
            && after.Links > before.Links && after.Diagnostic != before.Diagnostic, "The fixture poll does not write all four parts.");

        var frames = WriteAheadLog.Frames(database, from);
        var torn = new List<string>();
        foreach (var length in frames.Select(static f => f.Start).Append(frames[^1].End).Append((frames[^1].Start + frames[^1].End) / 2))
        {
            var cut = Path.Combine(folder, $"cut-{length}.db");
            WriteAheadLog.CopyCut(database, cut, length);
            var found = PollRows(cut);
            if (found != before && found != after) torn.Add(found.ToString());
            // The same reading arrives once more after the restart: nothing twice, nothing missing.
            await CollectAsync(await OpenAsync(cut), Poll(2, 'a'));
            Expect(PollRows(cut) == after, $"After a cut at {length} and a second try the ledger holds {PollRows(cut)} instead of {after}.");
            SqliteConnection.ClearAllPools();
        }
        Expect(torn.Count == 0, $"{torn.Count} of {frames.Count + 2} power cuts left part of a poll, for example {torn.FirstOrDefault()} between {before} and {after}.");
    });

    /// <summary>Observations and links are extra evidence: losing them never costs a quota reading. The rest stands or falls together.</summary>
    public static async Task PollFailuresStayApartAsync() => await InFolderAsync(async folder =>
    {
        foreach (var (table, scope) in new (string, char?)[]
                 {
                     ("codex_rate_limit_observations", 'a'), ("codex_rate_limit_observations", null), ("codex_rate_limit_account_links", 'a')
                 })
        {
            var database = Path.Combine(folder, $"{table}-{(scope is null ? "unscoped" : "scoped")}.db");
            var repository = await OpenAsync(database);
            await CollectAsync(repository, Poll(0, scope));
            var before = PollRows(database);
            Run(database, $"CREATE TRIGGER spec_refuse BEFORE INSERT ON {table} BEGIN SELECT RAISE(ABORT, 'spec'); END");
            var failures = CodexRateLimitObservationTelemetry.Snapshot().Failures;
            await CollectAsync(repository, Poll(1, scope));
            var rows = PollRows(database);
            Expect(rows.Samples == before.Samples * 2 && rows.Decided == before.Decided * 2 && rows.Diagnostic != before.Diagnostic,
                $"A refused row in {table} took a quota reading or its diagnostic with it: {rows}.");
            Expect(rows.Links == before.Links && rows.Observations == before.Observations * (table.EndsWith("links", StringComparison.Ordinal) ? 2 : 1),
                $"Unexpected evidence after a refused row in {table}: {rows}.");
            Expect(CodexRateLimitObservationTelemetry.Snapshot().Failures == failures + 1, $"A refused row in {table} was not counted.");
        }

        var whole = Path.Combine(folder, "whole.db");
        var ledger = await OpenAsync(whole);
        await CollectAsync(ledger, Poll(0, 'a'));
        var start = PollRows(whole);
        Run(whole, "CREATE TRIGGER spec_refuse BEFORE UPDATE ON source_diagnostics BEGIN SELECT RAISE(ABORT, 'spec'); END");
        var failed = false;
        try { await CollectAsync(ledger, Poll(1, 'a')); }
        catch (SqliteException) { failed = true; }
        Expect(failed, "A poll whose diagnostic could not be stored was reported as stored.");
        Expect(PollRows(whole) == start, $"A failed poll left something behind: {start} became {PollRows(whole)}.");
        Run(whole, "DROP TRIGGER spec_refuse");
        await CollectAsync(ledger, Poll(1, 'a'));
        Expect(PollRows(whole) is var second && second.Samples == start.Samples * 2 && second.Observations == start.Observations * 2
            && second.Links == start.Links * 2, $"The next try did not store the poll once: {PollRows(whole)}.");
    });

    // Exercise the poll's savepoint while its outer transaction is still observable. Resolve by name so that
    // the specs can also be built against the baseline without the combined poll write.
    private static Task<Exception?> TryEvidenceAsync(SqliteTransaction transaction, Func<Task> step)
    {
        var method = typeof(TelemetryRepository).GetMethod("TryStoreQuotaEvidenceAsync", BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("The quota poll does not isolate its evidence in a savepoint.");
        return (Task<Exception?>)method.Invoke(null, [transaction, step, CancellationToken.None])!;
    }

    public static async Task PollPreservesStorageFailureAsync()
    {
        var isStorageFailure = typeof(CodexQuotaCollector).GetMethod("IsStorageFailure", BindingFlags.NonPublic | BindingFlags.Static)!
            .CreateDelegate<Func<Exception, bool>>();
        foreach (var code in new[] { 13, 10 })
        {
            await using var connection = new SqliteConnection("Data Source=:memory:;Pooling=False");
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE readings(data BLOB); PRAGMA max_page_count=2;";
            await command.ExecuteNonQueryAsync();
            await using var transaction = connection.BeginTransaction();
            command.Transaction = transaction;
            SqliteException? original = null;
            async Task FailAsync()
            {
                try
                {
                    if (code == 10)
                    {
                        // Make ROLLBACK TO fail with SQLITE_ERROR, as when SQLite has lost the savepoint.
                        await transaction.ReleaseAsync("evidence", CancellationToken.None);
                        throw new SqliteException("Simulated I/O error", code);
                    }
                    // The in-memory page limit forces a real SQLITE_FULL and SQLite aborts the transaction.
                    command.CommandText = "INSERT INTO readings VALUES(zeroblob(1048576));";
                    await command.ExecuteNonQueryAsync();
                }
                catch (SqliteException e)
                {
                    original = e;
                    throw;
                }
            }

            try
            {
                await TryEvidenceAsync(transaction, FailAsync);
                throw new InvalidOperationException($"SQLite error {code} was treated as optional evidence.");
            }
            catch (SqliteException e)
            {
                Expect(ReferenceEquals(e, original) && e.SqliteErrorCode == code && isStorageFailure(e),
                    $"Expected the original SQLite error {code} to reach quota backoff, got {e}.");
            }
        }
    }

    public static async Task PollReleasesSavepointAsync()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:;Pooling=False");
        await connection.OpenAsync();
        await using var transaction = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "CREATE TABLE readings(id INTEGER PRIMARY KEY); INSERT INTO readings VALUES(1);";
        await command.ExecuteNonQueryAsync();

        async Task ExpectReleasedAsync()
        {
            try { await transaction.ReleaseAsync("evidence", CancellationToken.None); }
            catch (SqliteException e) when (e.SqliteErrorCode == 1 && e.Message.Contains("no such savepoint", StringComparison.Ordinal)) { return; }
            throw new InvalidOperationException("The evidence savepoint is still on the transaction stack.");
        }

        command.CommandText = "INSERT INTO readings VALUES(2); INSERT INTO readings VALUES(1);";
        var refused = await TryEvidenceAsync(transaction, () => command.ExecuteNonQueryAsync());
        Expect(refused is SqliteException { SqliteErrorCode: 19 }, "The duplicate reading was not refused.");
        await ExpectReleasedAsync();
        command.CommandText = "INSERT INTO readings VALUES(3);";
        Expect(await TryEvidenceAsync(transaction, () => command.ExecuteNonQueryAsync()) is null,
            "A later evidence step could not use the outer transaction.");
        await ExpectReleasedAsync();
        await transaction.CommitAsync();
        command.Transaction = null;
        command.CommandText = "SELECT sum(id) FROM readings;";
        Expect((long)(await command.ExecuteScalarAsync())! == 4, "The rollback lost the outer reading or retained partial evidence.");
    }

    // ---- what a commit survives ------------------------------------------------------------------------------------

    /// <summary>The settings of the connection the store itself would write with.</summary>
    private static async Task<(long Synchronous, long CheckpointPages)> SettingsAsync(object store)
    {
        var method = store.GetType().GetMethod("OpenAsync", BindingFlags.Instance | BindingFlags.NonPublic, [typeof(CancellationToken)])
            ?? throw new InvalidOperationException(store.GetType().Name + " no longer opens its connections in one place.");
        await using var connection = await (Task<SqliteConnection>)method.Invoke(store, [CancellationToken.None])!;
        long Read(string name)
        {
            using var command = connection.CreateCommand();
            command.CommandText = $"PRAGMA {name};";
            return (long)command.ExecuteScalar()!;
        }
        return (Read("synchronous"), Read("wal_autocheckpoint"));
    }

    public static async Task MainLedgerFlushesEveryCommitAsync() => await InFolderAsync(async folder =>
    {
        var database = Path.Combine(folder, "tokenscope.db");
        foreach (var start in new[] { "the first start", "an ordinary start" })
        {
            var repository = await OpenAsync(database);
            // The connection that prepared the database went back to the pool. The next commits use it.
            var settings = await SettingsAsync(repository);
            Expect(settings == (Full, CheckpointPages), $"After {start} the main ledger commits with synchronous={settings.Synchronous}, "
                + $"wal_autocheckpoint={settings.CheckpointPages}; a power cut could take booked usage.");
            repository.ClearIdleConnectionPool();
            Expect(await SettingsAsync(repository) == (Full, CheckpointPages), $"A new connection after {start} does not flush its commits.");
            SqliteConnection.ClearAllPools();
        }
    });

    public static async Task ClaudeLedgerFlushesEveryCommitAsync() => await InFolderAsync(async folder =>
    {
        const int messages = 300;
        var database = Path.Combine(folder, "claude-code.db");
        var store = new ClaudeCodeStore(database);
        await store.InitializeAsync();
        using var open = WriteAheadLog.KeepOpen(database);
        var before = BytesWritten();
        for (var n = 1; n <= messages; n++)
            await store.ApplyAsync(Path.Combine(folder, "session.jsonl"), "session", "fixture", false,
                [new(ClaudeTranscriptKind.Usage, "session", At.AddSeconds(n))
                {
                    MessageKey = $"message-{n:D4}", Model = "claude-opus-5-5", Speed = "standard",
                    InputTokens = 11 + n, OutputTokens = 2, CacheReadTokens = 5, CacheWrite5mTokens = 3, CacheWrite1hTokens = 4
                }], n * 100, n * 100, At.AddSeconds(n));
        if (before is { } start && BytesWritten() is { } end)
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"MEASURE claude ledger: {(end - start) / 1024.0 / messages:F1} KB written per message, log and database together"));
        Expect((long)Run(database, "SELECT count(*) FROM cc_messages")! == messages, "The fixture messages were not stored.");
        var settings = await SettingsAsync(store);
        Expect(settings == (Full, CheckpointPages), $"The Claude ledger commits with synchronous={settings.Synchronous}, "
            + $"wal_autocheckpoint={settings.CheckpointPages}.");
    });

    public static async Task RuntimeJournalDoesNotFlushEveryEntryAsync() => await InFolderAsync(async folder =>
    {
        var journal = new RuntimeJournal(Path.Combine(folder, "runtime-journal.db"));
        await journal.StartRunAsync("run", 1, "spec", "spec");
        await journal.HeartbeatAsync();
        Expect((await journal.GetRecentRunsAsync(10)).Count == 1, "The journal lost its run.");
        var settings = await SettingsAsync(journal);
        Expect(settings.Synchronous == Normal, $"The runtime journal forces a disk flush for every entry (synchronous={settings.Synchronous}).");
    });

    /// <summary>What this process handed to write calls, where the system counts it.</summary>
    private static long? BytesWritten() => !File.Exists("/proc/self/io") ? null
        : long.Parse(File.ReadLines("/proc/self/io").First(static line => line.StartsWith("wchar:", StringComparison.Ordinal))[6..], CultureInfo.InvariantCulture);
}
