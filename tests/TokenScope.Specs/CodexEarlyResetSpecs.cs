using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Domain;
using TokenScope.Core.Storage;

/// <summary>
/// A Codex allowance that is reset before its time: the new reading is current with the next one, one odd reading
/// blocks nothing, and the page is told what is being waited for. Times and percentages are made up, except that the
/// first case has the spacing seen on 12-14, when five readings in a row stayed waiting for 28 minutes.
/// </summary>
internal static class CodexEarlyResetSpecs
{
    private const int Week = 7 * 24 * 60;

    public static async Task UnusedPeriodAsync()
    {
        await using var world = new World();
        var old = world.Now.AddDays(3);
        await world.PollAsync(-60, 25, old);
        // Nothing has been used since the reset, so each answer names "now plus seven days" as its end.
        await world.PollAsync(-31, 0, World.At(world.Now, -31).AddMinutes(Week));
        Check((await world.WindowAsync()).Used == 25, "one reading confirmed itself");
        await world.PollAsync(-25.95, 0, World.At(world.Now, -25.95).AddMinutes(Week));
        var window = await world.WindowAsync();
        Check(window is { Used: 0, Waiting: null }, "the second reading of the new period did not make it current");
        // Idle for longer than any tolerance, and then the first request fixes the end.
        await world.PollAsync(-12, 0, World.At(world.Now, -12).AddMinutes(Week));
        await world.PollAsync(-6, 1, World.At(world.Now, -9).AddMinutes(Week));
        await world.PollAsync(-1, 2, World.At(world.Now, -9).AddMinutes(Week));
        Check(await world.StatesAsync() == "accepted 6", "a later reading of the same period waited: " + await world.StatesAsync());
        Check(await world.ScalarAsync("SELECT COUNT(*) FROM confirmed_quota_resets") == 1, "the moving end counted as further resets");
        Check((await world.WindowAsync()).Used == 2, "the newest reading is not current");
    }

    public static async Task OddReadingAsync()
    {
        await using var world = new World();
        var end = world.Now.AddDays(3);
        await world.PollAsync(-40, 50, end);
        // Another account's answer, or a wrong one: its end and its percentage are both different.
        await world.PollAsync(-30, 7, end.AddHours(-31));
        Check((await world.WindowAsync()).Used == 50, "a single foreign reading became current");
        // More than two points were used meanwhile. Until now this and every later reading waited for the next week.
        await world.PollAsync(-10, 54, end);
        Check(await world.WindowAsync() is { Used: 54, Waiting: null }, "an odd reading blocked the next real one");
        await world.PollAsync(-5, 55, end);
        Check(await world.StatesAsync() == "accepted 3, rejected 1", await world.StatesAsync());

        // Two odd ones in a row that do not agree with each other prove nothing either.
        await world.PollAsync(-4, 3, end.AddHours(-31));
        await world.PollAsync(-3, 80, end.AddHours(-9));
        Check((await world.WindowAsync()).Used == 55, "two foreign readings that disagree became current");
        await world.PollAsync(-2, 56, end);
        await world.PollAsync(-1, 56, end);
        Check((await world.WindowAsync()).Used == 56, "two odd readings blocked the next real one");
        Check(await world.StatesAsync() == "accepted 5, rejected 3", await world.StatesAsync());
    }

    public static async Task WaitingIsNamedAsync()
    {
        await using var world = new World();
        var old = world.Now.AddDays(3);
        await world.PollAsync(-9, 41, old);
        Check(await world.WindowAsync() is { Used: 41, Stale: false, LastGood: false, Waiting: null }, "an ordinary reading");
        await world.PollAsync(-4, 0, World.At(world.Now, -4).AddMinutes(Week));
        var window = await world.WindowAsync();
        Check(window is { Used: 41, Stale: true, LastGood: true, Waiting: 0 } && window.WaitingSince == World.At(world.Now, -4),
            "the old number was still called current while a newer reading waited");
        await world.PollAsync(-3, 0, World.At(world.Now, -3).AddMinutes(Week));
        Check(await world.WindowAsync() is { Used: 0, Stale: false, Waiting: null }, "the confirmed reading is not the current one");
    }

    public static async Task OtherSourceAsync()
    {
        await using var world = new World();
        var old = world.Now.AddDays(3);
        var end = World.At(world.Now, -6).AddMinutes(Week);
        await world.PollAsync(-14, 41, old);
        await world.RolloutAsync(-10, 41, old);
        await world.PollAsync(-5, 0, end);
        await world.PollAsync(-4, 0, end);
        Check(await world.WindowAsync() is { Used: 0, Conflict: false }, "the last rollout from before the reset contradicted the new window");
        // Both speak about the same window. What was used after the poll contradicts nothing, and less than that still does.
        await world.RolloutAsync(-3, 9, end);
        Check(await world.WindowAsync() is { Used: 9, Conflict: false }, "what was used after the poll contradicted it");
        await world.PollAsync(-2.5, 6, end);
        Check(await world.WindowAsync() is { Used: 6, Conflict: true }, "two different readings of one window agreed");
        await world.RolloutAsync(-2, 6, end);
        Check(await world.WindowAsync() is { Used: 6, Conflict: false }, "the sources agree again");
        // A window that did not begin after the older reading is another window, not a reset.
        await world.RolloutAsync(-1, 41, end.AddHours(-20));
        Check(await world.WindowAsync() is { Conflict: true }, "an unexplained other window was not reported");

        // The running session shows the reset first. The first poll after it says the same and is nothing to wait for.
        await using var first = new World();
        await first.PollAsync(-14, 41, old);
        await first.RolloutAsync(-5, 0, end);
        await first.PollAsync(-4, 0, end);
        Check(await first.WindowAsync() is { Used: 0, Stale: false, Conflict: false, Waiting: null }, "the page waits for what it already shows");

        // The reset kept the end of the window. Usage never falls before that end, so the older rollout is from before it.
        await using var kept = new World();
        await kept.PollAsync(-14, 41, old);
        await kept.RolloutAsync(-10, 41, old);
        await kept.PollAsync(-5, 0, old);
        await kept.PollAsync(-4, 0, old);
        Check(await kept.WindowAsync() is { Used: 0, Conflict: false }, "the last rollout from before the reset contradicted the same window after it");
        await kept.PollAsync(-3, 4, old);
        Check(await kept.WindowAsync() is { Used: 4, Conflict: false }, "the old rollout contradicts again as soon as something has been used");
        // A source that lags a little is still named.
        await kept.PollAsync(-2, 9, old);
        await kept.RolloutAsync(-1, 6, old);
        Check(await kept.WindowAsync() is { Conflict: true }, "two different readings of one window agreed");
    }

    public static async Task StuckReadingsAsync()
    {
        await using var world = new World();
        var old = world.Now.AddDays(3);
        await world.PollAsync(-90, 25, old);
        // As the earlier rule left them on 12-14.
        for (var i = 0; i < 5; i++) await world.LeaveWaitingAsync(-60 + i * 5.05, 0, World.At(world.Now, -60 + i * 5.05).AddMinutes(Week));
        await world.PollAsync(-30, 0, World.At(world.Now, -30).AddMinutes(Week));
        Check((await world.WindowAsync()).Used == 0, "the next reading did not end the wait");
        await world.PollAsync(-29, 0, World.At(world.Now, -29).AddMinutes(Week));

        // And as it left them when one odd reading had come first: everything after it.
        var end = World.At(world.Now, -29).AddMinutes(Week);
        await world.PollAsync(-28, 40, end);
        await world.LeaveWaitingAsync(-27, 3, end.AddHours(-31));
        for (var i = 0; i < 40; i++) await world.LeaveWaitingAsync(-26 + i * .5, 43 + i / 4, end);
        var raw = await world.RawAsync();
        await world.PollAsync(-5, 54, end);
        Check(await world.WindowAsync() is { Used: 54, Stale: false }, "a stuck ledger did not take the next reading");
        await world.PollAsync(-4, 54, end);
        await world.PollAsync(-3, 55, end);
        Check(await world.ScalarAsync("SELECT COUNT(*) FROM quota_sample_admissions WHERE admission_state='pending'") == 0,
            "readings are still waiting: " + await world.StatesAsync());
        Check(await world.StatesAsync() == "accepted 52, rejected 1", await world.StatesAsync());
        Check((await world.RawAsync()).StartsWith(raw, StringComparison.Ordinal), "a stored reading was rewritten");

        // The same readings from the beginning, and after a restart: the same verdicts.
        var verdicts = await world.VerdictsAsync();
        await using var again = new World(world.Now);
        await again.ReplayAsync(world);
        Check(await again.VerdictsAsync() == verdicts, "a ledger that was never stuck says something else");
    }

    internal sealed record Shown(double Used, bool Stale, bool LastGood, bool Conflict, double? Waiting, DateTimeOffset? WaitingSince);

    /// <summary>A repository with one official source and one rollout source for the weekly window of one account.</summary>
    internal sealed class World : IAsyncDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "tokenscope-codex-reset-" + Guid.NewGuid().ToString("N"));
        private readonly TelemetryRepository _store;
        private readonly List<QuotaSampleWrite> _polls = [];
        private bool _ready;

        public World(DateTimeOffset? now = null)
        {
            Directory.CreateDirectory(_root);
            _store = new TelemetryRepository(Database);
            var at = now ?? DateTimeOffset.UtcNow;
            Now = new DateTimeOffset(at.Ticks - at.Ticks % TimeSpan.TicksPerSecond, TimeSpan.Zero);
        }

        public DateTimeOffset Now { get; }
        private string Database => Path.Combine(_root, "spec.db");
        private static QuotaAccountScopeV12 Scope => TelemetryRepository.CreateAccountReadEmailScopeV12("chatgpt", "owner@example.test")!;

        public static DateTimeOffset At(DateTimeOffset now, double minutes) => now.AddSeconds(Math.Round(minutes * 60));

        public Task PollAsync(double minutes, double used, DateTimeOffset reset) => PollAsync(Sample(minutes, used, reset));

        private async Task PollAsync(QuotaSampleWrite sample)
        {
            await ReadyAsync();
            await _store.StoreQuotaSamplesV12Async([TelemetryRepository.CreateQuotaEnvelopeV12(sample, Scope)]);
            _polls.Add(sample);
        }

        public async Task RolloutAsync(double minutes, double used, DateTimeOffset reset, int length = Week, string plan = "pro", double? fetched = null)
        {
            await ReadyAsync();
            var at = At(Now, minutes);
            await _store.InsertQuotaSampleAsync("rollout-" + at.ToUnixTimeSeconds(), "codex", "session", at,
                new QuotaWindow("primary", used, length, reset, plan, ProvenanceGrade.OfficialLive)
                { Source = QuotaSources.CodexLocalJsonl, FetchedAt = fetched is { } late ? At(Now, late) : at });
        }

        /// <summary>A reading that was stored but never decided.</summary>
        public async Task LeaveWaitingAsync(double minutes, double used, DateTimeOffset reset)
        {
            var sample = Sample(minutes, used, reset);
            await using var connection = Open();
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO quota_samples (event_key, provider, session_id, observed_at, window_name, used_percent, window_minutes,
                    resets_at, plan_type, provenance, source, fetched_at, quality_epoch)
                SELECT $key, provider, session_id, $at, window_name, $used, window_minutes, $reset, plan_type, provenance, source, $at, quality_epoch
                FROM quota_samples WHERE source = 'codex_app_server_v2' LIMIT 1;
                UPDATE quota_sample_admissions SET (account_scope_hash, account_scope_source, series_key) =
                    (SELECT account_scope_hash, account_scope_source, series_key FROM quota_sample_admissions WHERE admission_state = 'accepted' LIMIT 1),
                    material_fingerprint = $print, reason_code = 'awaiting_previous_candidate'
                WHERE event_key = $key;
                """;
            command.Parameters.AddWithValue("$key", sample.EventKey);
            command.Parameters.AddWithValue("$at", sample.Timestamp.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
            command.Parameters.AddWithValue("$used", used);
            command.Parameters.AddWithValue("$reset", reset.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
            command.Parameters.AddWithValue("$print", TelemetryRepository.CreateQuotaMaterialFingerprintV12(sample));
            await command.ExecuteNonQueryAsync();
            _polls.Add(sample);
        }

        /// <summary>Every official reading of another world, one after the other, with a new process in the middle.</summary>
        public async Task ReplayAsync(World other)
        {
            foreach (var (sample, index) in other._polls.OrderBy(p => p.Timestamp).Select((p, i) => (p, i)))
            {
                if (index == other._polls.Count / 2) SqliteConnection.ClearAllPools();
                await PollAsync(sample);
            }
            // The last one again, as a poll that brings nothing new does.
            await PollAsync(other._polls.MaxBy(p => p.Timestamp)!);
        }

        /// <summary>The window as the page gets it.</summary>
        public async Task<Shown> WindowAsync()
        {
            var window = (await _store.GetQuotaWindowsAsync()).Single();
            var waiting = JsonSerializer.SerializeToElement(window).TryGetProperty("Waiting", out var reading) ? reading : default;
            var named = waiting.ValueKind == JsonValueKind.Object;
            return new(window.UsedPercent, window.IsStale, window.IsLastGood, window.HasConflict,
                named ? waiting.GetProperty("UsedPercent").GetDouble() : null,
                named ? waiting.GetProperty("ObservedAt").GetDateTimeOffset() : null);
        }

        /// <summary>What the overview and the tray name as the limit that counts.</summary>
        public async Task<double?> LeadAsync() => (await _store.GetOverviewAsync()).Codex.QuotaAssessment.Lead?.UsedPercent;

        public async Task<string> StatesAsync() => await TextAsync("""
            SELECT group_concat(admission_state || ' ' || n, ', ') FROM (SELECT admission_state, COUNT(*) AS n
                FROM quota_sample_admissions WHERE reason_code <> 'legacy_current_v12' GROUP BY 1 ORDER BY 1)
            """);

        public Task<string> VerdictsAsync() => TextAsync("""
            SELECT group_concat(event_key || '=' || admission_state, ' ') FROM
                (SELECT event_key, admission_state FROM quota_sample_admissions ORDER BY event_key)
            """);

        public Task<string> RawAsync() => TextAsync("""
            SELECT group_concat(event_key || '|' || observed_at || '|' || used_percent || '|' || resets_at || '|' || fetched_at, char(10))
            FROM (SELECT * FROM quota_samples ORDER BY rowid)
            """);

        public async Task<long> ScalarAsync(string sql) => long.Parse(await TextAsync(sql), CultureInfo.InvariantCulture);

        private async Task<string> TextAsync(string sql)
        {
            await using var connection = Open();
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            return Convert.ToString(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture) ?? "";
        }

        private QuotaSampleWrite Sample(double minutes, double used, DateTimeOffset reset)
        {
            var at = At(Now, minutes);
            return new("poll-" + at.ToUnixTimeSeconds(), "codex", null, at,
                new QuotaWindow("primary", used, Week, reset, "pro", ProvenanceGrade.OfficialLive)
                { Source = QuotaSources.CodexAppServerV2, FetchedAt = at });
        }

        private async Task ReadyAsync()
        {
            if (_ready) return;
            await _store.InitializeAsync(runAccountingQualityDiagnostic: false);
            _ready = true;
        }

        private SqliteConnection Open() => new(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString());

        public ValueTask DisposeAsync()
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(_root, recursive: true);
            return ValueTask.CompletedTask;
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
