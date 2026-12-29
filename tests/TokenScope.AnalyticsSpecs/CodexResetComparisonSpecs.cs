using System.Globalization;
using System.Reflection;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Domain;
using TokenScope.Core.Storage;

/// <summary>
/// The same for the Codex allowance: polls every one, five or fifteen minutes, a period that has no end of its own until
/// the first request, early resets, wrong answers in between, another login, and rollout lines of the running sessions.
/// </summary>
internal static class CodexResetComparisonSpecs
{
    private static readonly string[] Themes =
    [
        "moved", "moved_idle", "moved_asleep", "kept", "seen_late", "jitter", "foreign_once", "foreign_burst", "login_change", "server_lag", "mixed"
    ];
    private static readonly (string Name, int Minutes)[] Windows = [("primary", 300), ("secondary", 10080)];
    private static readonly MethodInfo Read = typeof(TelemetryRepository).GetMethod("ReadQuotaWindowStatusesAsync", BindingFlags.NonPublic | BindingFlags.Static)!;

    public static async Task RunAsync()
    {
        var scores = await ResetComparison.PlayAsync("codex", Themes, 2, PlayAsync);
        foreach (var (theme, score) in scores)
        {
            Expect(score.Differs == 0, $"{theme}: a restart between the readings gave other verdicts.");
            // One reading is refused when an answer from before the reset comes right after it.
            Expect(score.OwnAtEnd >= (theme is "server_lag" or "foreign_burst" or "mixed" ? .9 : .97) * score.Own, $"{theme}: own readings are refused for good: {score}");
            if (theme is "foreign_once") Expect(score.ForeignShown == 0, $"{theme}: one foreign answer was shown: {score}");
        }
    }

    private static async Task<ResetScore> PlayAsync(int seed, string theme)
    {
        var story = new Story(seed, theme).Play();
        var score = new ResetScore { Strings = 1 };
        await using var book = await Book.CreateAsync();
        var newest = new Dictionary<string, Reading>();
        var waiting = new List<Reading>();
        var watches = Windows.ToDictionary(w => w.Name, _ => new ResetComparison.Watch());
        var arrived = new Dictionary<(string, DateTimeOffset, string), Reading>();
        foreach (var batch in story.Readings.GroupBy(r => (r.At, r.Rollout)).OrderBy(g => g.Key.At))
        {
            var now = batch.Key.At;
            await book.StoreAsync([.. batch]);
            foreach (var r in batch)
            {
                arrived[(r.Window, r.At, r.Source)] = r;
                if (r.Truth == ReadingTruth.Own && !r.Rollout)
                {
                    foreach (var before in waiting.Where(w => w.Window == r.Window).ToArray())
                    {
                        waiting.Remove(before);
                        if (await book.CountsAsync(before)) score.OwnByNext++;
                    }
                    if (r.At >= story.Since)
                    {
                        score.Own++;
                        if (await book.CountsAsync(r)) score.OwnAtOnce++;
                        waiting.Add(r);
                    }
                }
                else if (r.Truth == ReadingTruth.Foreign) score.Foreign++;
                if (r.Truth == ReadingTruth.Own) newest[r.Window] = r;
            }
            foreach (var status in await book.WindowsAsync(now))
            {
                if (!newest.TryGetValue(status.WindowName, out var last)) continue;
                var held = JsonSerializer.SerializeToElement(status).TryGetProperty("Waiting", out _);
                watches[status.WindowName].See(score, now, last.At, status.ObservedAt == last.At && !status.HasConflict,
                    held || status.HasConflict || status.IsStale);
                if (arrived[(status.WindowName, status.ObservedAt, status.Source)] is not { Truth: ReadingTruth.Foreign, Shown: false } foreign) continue;
                foreign.Shown = true;
                score.ForeignShown++;
            }
        }
        foreach (var r in arrived.Values.Where(r => !r.Rollout))
        {
            if (r.Truth == ReadingTruth.Before || !await book.CountsAsync(r)) continue;
            if (r.Truth == ReadingTruth.Foreign) score.ForeignAtEnd++;
            else if (r.At >= story.Since) score.OwnAtEnd++;
        }
        foreach (var r in waiting) if (await book.CountsAsync(r)) score.OwnByNext++;

        if (seed / Themes.Length % 4 != 0) return score;
        score.Again = 1;
        await using var again = await Book.CreateAsync();
        var count = 0;
        foreach (var batch in story.Readings.GroupBy(r => (r.At, r.Rollout)).OrderBy(g => g.Key.At))
        {
            await again.StoreAsync([.. batch]);
            if (++count % 9 == seed % 9) await again.RestartAsync();
        }
        if (await again.VerdictsAsync() != await book.VerdictsAsync()) score.Differs = 1;
        return score;
    }

    internal sealed record Reading(DateTimeOffset At, string Window, int Minutes, double Used, DateTimeOffset Reset, string Login, bool Rollout, ReadingTruth Truth)
    {
        public bool Shown { get; set; }
        public string Source => Rollout ? QuotaSources.CodexLocalJsonl : QuotaSources.CodexAppServerV2;
        public string Key => string.Create(CultureInfo.InvariantCulture, $"{Source}-{Window}-{At.ToUnixTimeMilliseconds()}");
    }

    internal sealed class Book : IAsyncDisposable
    {
        private readonly DirectoryInfo _root;
        private readonly bool _kept;
        private TelemetryRepository _store = null!;
        private SqliteConnection _reader = null!;
        private string Database => Path.Combine(_root.FullName, "book.db");

        private Book(string? directory)
        {
            _kept = directory != null;
            _root = directory != null ? Directory.CreateDirectory(directory) : Directory.CreateTempSubdirectory("ts-codex-book-");
        }

        /// <summary>A directory that is named goes on with its database and is kept.</summary>
        public static async Task<Book> CreateAsync(string? directory = null)
        {
            var book = new Book(directory);
            await book.RestartAsync();
            return book;
        }

        public async Task RestartAsync()
        {
            if (_reader != null) await _reader.DisposeAsync();
            _store = new TelemetryRepository(Database);
            await _store.InitializeAsync(runAccountingQualityDiagnostic: false);
            _reader = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString());
            await _reader.OpenAsync();
        }

        public async Task StoreAsync(IReadOnlyList<Reading> batch)
        {
            static QuotaWindow Window(Reading r) =>
                new(r.Window, r.Used, r.Minutes, r.Reset, "pro", ProvenanceGrade.OfficialLive) { Source = r.Source, FetchedAt = r.At };
            if (batch[0].Rollout)
                foreach (var r in batch) await _store.InsertQuotaSampleAsync(r.Key, "codex", "session", r.At, Window(r));
            else
                await _store.StoreQuotaSamplesV12Async([.. batch.Select(r => TelemetryRepository.CreateQuotaEnvelopeV12(
                    new(r.Key, "codex", null, r.At, Window(r)), TelemetryRepository.CreateAccountReadEmailScopeV12("chatgpt", r.Login + "@example.test")))]);
        }

        public Task<IReadOnlyList<QuotaWindowStatus>> WindowsAsync(DateTimeOffset now) =>
            (Task<IReadOnlyList<QuotaWindowStatus>>)Read.Invoke(null, [_reader, "codex", now, CancellationToken.None, false])!;

        public async Task<bool> CountsAsync(Reading r) =>
            await TextAsync("SELECT admission_state FROM quota_sample_admissions WHERE event_key = $key", r.Key) == "accepted";

        public Task<string> VerdictsAsync() => TextAsync("""
            SELECT group_concat(event_key || '=' || admission_state || '/' || reason_code, ' ')
            FROM (SELECT * FROM quota_sample_admissions ORDER BY event_key)
            """);

        private async Task<string> TextAsync(string sql, string? key = null)
        {
            await using var command = _reader.CreateCommand();
            command.CommandText = sql;
            if (key != null) command.Parameters.AddWithValue("$key", key);
            return Convert.ToString(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture) ?? "";
        }

        public async ValueTask DisposeAsync()
        {
            await _reader.DisposeAsync();
            SqliteConnection.ClearAllPools();
            if (!_kept) await Task.Run(() => _root.Delete(recursive: true));
        }
    }

    /// <summary>The allowance of one login. A period begins with its first request; until then its end is "now plus the window".</summary>
    private sealed class Allowance(string login, Random random)
    {
        public string Login { get; } = login;
        private readonly DateTimeOffset?[] _ends = new DateTimeOffset?[2];
        private readonly double[] _used = [random.NextDouble() * 70, random.NextDouble() * 90];
        private readonly double _pace = 1 + random.NextDouble() * 20;
        private DateTimeOffset _at;

        public void Begin(DateTimeOffset at)
        {
            _at = at;
            for (var i = 0; i < 2; i++) _ends[i] = Second(at.AddMinutes(random.NextDouble() * Windows[i].Minutes));
        }

        public void Pass(DateTimeOffset at, bool working)
        {
            var hours = Math.Min((at - _at).TotalHours, 4) * random.NextDouble() * 2;
            _at = at;
            for (var i = 0; i < 2; i++)
            {
                if (_ends[i] <= at) (_ends[i], _used[i]) = (null, 0);
                if (!working) continue;
                _ends[i] ??= Second(at.AddMinutes(Windows[i].Minutes));
                _used[i] = Math.Min(100, _used[i] + hours * _pace * (i == 0 ? 5 : 1));
            }
        }

        public void Reset(bool keepsEnds)
        {
            for (var i = 0; i < 2; i++)
            {
                _used[i] = 0;
                if (!keepsEnds) _ends[i] = null;
            }
        }

        public Allowance Copy()
        {
            var copy = new Allowance(Login, random) { _at = _at };
            _ends.CopyTo(copy._ends, 0);
            _used.CopyTo(copy._used, 0);
            return copy;
        }

        public IEnumerable<Reading> Read(DateTimeOffset at, double jitter, string named, bool rollout, ReadingTruth truth)
        {
            for (var i = 0; i < 2; i++)
                yield return new(at, Windows[i].Name, Windows[i].Minutes, Math.Floor(_used[i]),
                    Second((_ends[i] ?? at.AddMinutes(Windows[i].Minutes)).AddSeconds((random.NextDouble() - .5) * 2 * jitter)), named, rollout, truth);
        }

        private static DateTimeOffset Second(DateTimeOffset at) => new(at.Ticks - at.Ticks % TimeSpan.TicksPerSecond, TimeSpan.Zero);
    }

    internal sealed class Story
    {
        public List<Reading> Readings { get; } = [];
        public DateTimeOffset Since { get; }
        private readonly Random _random;
        private readonly List<(DateTimeOffset At, Action<DateTimeOffset> Do)> _ticks = [];
        private readonly HashSet<DateTimeOffset> _taken = [];

        public Story(int seed, string theme)
        {
            _random = new Random(seed * 6271 + 5);
            string[] resets = ["moved", "moved_idle", "kept"], troubles = ["foreign_once", "foreign_burst", "login_change", "server_lag"];
            string[] parts = theme == "mixed" ? [resets[_random.Next(3)], troubles[_random.Next(4)]] : [theme];
            bool Is(string part) => parts.Contains(part);
            var jitter = Is("jitter") ? 2 + _random.NextDouble() * 118 : 1;

            // In the past, so that no reading is newer than the clock of this computer.
            var start = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero).AddSeconds(_random.Next(5 * 86400));
            var mine = new Allowance("one", _random);
            var other = new Allowance("two", _random);
            mine.Begin(start);
            other.Begin(start);
            var turn = start.AddMinutes(Between(12, 30));
            var reset = Is("moved") || Is("moved_idle") || Is("moved_asleep") || Is("kept") || Is("seen_late") || Is("server_lag");
            Since = reset ? turn : start;
            var seen = Is("seen_late") ? turn.AddHours(Between(1, 40)) : turn;
            var end = seen.AddMinutes(Is("moved_asleep") ? 120 : Between(40, 70));
            var idle = Is("moved_idle") || Is("moved_asleep");
            var wakes = idle ? turn.AddMinutes(Between(25, 60)) : turn;
            var from = reset ? turn.AddMinutes(Between(3, 20)) : turn;
            var change = Is("login_change") ? from : DateTimeOffset.MaxValue;

            Polls(start, turn, 60, true);
            Polls(seen, end, Is("moved_asleep") ? 900 : idle ? 300 : _random.Next(4) == 0 ? 300 : 60, !idle);
            if (_random.Next(5) < 2) Rollouts(start, turn);
            if (_random.Next(5) < 2) Rollouts(idle ? wakes : seen, end);

            Allowance? before = null;
            if (reset) At(turn, t =>
            {
                mine.Pass(t, true);
                before = mine.Copy();
                mine.Reset(keepsEnds: Is("kept") || Is("server_lag") && !Is("moved") && !Is("moved_idle") && _random.Next(2) == 0);
            });
            if (Is("server_lag"))
                for (var i = _random.Next(1, 4); i > 0; i--)
                    At(turn.AddSeconds(Between(1, 100)), t => Readings.AddRange(before!.Read(t, jitter, mine.Login, false, ReadingTruth.Before)));
            if (Is("foreign_once") || Is("foreign_burst"))
                for (var i = Is("foreign_once") ? 1 : _random.Next(2, 8); i > 0; i--)
                    At(from.AddSeconds(Between(0, Is("foreign_once") ? 1 : 1200)), t =>
                    {
                        other.Pass(t, true);
                        Readings.AddRange(other.Read(t, jitter, mine.Login, false, ReadingTruth.Foreign));
                    });

            void Polls(DateTimeOffset first, DateTimeOffset last, double every, bool working)
            {
                // The answer takes a second or two, so polls are never exactly as far apart as they are planned.
                for (var t = first.AddSeconds(Between(1, every)); t < last; t = t.AddSeconds(every + Between(1, 3)))
                    At(t, now =>
                    {
                        var login = now >= change ? other : mine;
                        login.Pass(now, working || now >= wakes);
                        Readings.AddRange(login.Read(now, jitter, login.Login, false, ReadingTruth.Own));
                    });
            }

            void Rollouts(DateTimeOffset first, DateTimeOffset last)
            {
                for (var t = first.AddSeconds(Between(5, 100)); t < last; t = t.AddSeconds(Between(15, 240)))
                    At(t, now =>
                    {
                        var login = now >= change ? other : mine;
                        login.Pass(now, true);
                        Readings.AddRange(login.Read(now, jitter, login.Login, true, ReadingTruth.Own));
                    });
            }
        }

        private double Between(double low, double high) => low + _random.NextDouble() * (high - low);
        private void At(DateTimeOffset at, Action<DateTimeOffset> act) => _ticks.Add((at, act));

        public Story Play()
        {
            foreach (var (at, act) in _ticks.OrderBy(t => t.At))
            {
                var ms = new DateTimeOffset(at.Ticks - at.Ticks % TimeSpan.TicksPerMillisecond, TimeSpan.Zero);
                while (!_taken.Add(ms)) ms = ms.AddMilliseconds(1);
                act(ms);
            }
            return this;
        }
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
