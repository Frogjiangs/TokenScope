using System.Text.Json;
using TokenScope.Core.Analytics;
using TokenScope.Core.Domain;

/// <summary>
/// A projection that keeps its days must show exactly what one computed from the start shows, whatever
/// arrived late, was corrected, moved to another conversation, backfilled or withdrawn in between.
/// </summary>
internal static class OverviewProjectionSpecs
{
    private static readonly DateTimeOffset Start = new(2026, 10, 27, 13, 20, 0, TimeSpan.Zero);
    private static readonly string[] Zones = ["America/New_York", "Asia/Shanghai", "UTC", "Asia/Kathmandu", "Australia/Lord_Howe"];
    private static readonly string?[] Models = ["gpt-6.3-astra", "gpt-6.2-sol", "claude-opus-5-6", "claude opus 5.6", null, "odd/model"];
    private static readonly (int Hours, int Seconds)[] Ranges = [(1, 60), (1, 60), (6, 300), (24, 900), (168, 3600), (720, 14400), (2160, 43200)];

    public static async Task RandomHistoriesAsync()
    {
        var compared = 0;
        await RandomSeeds.RunAsync("overview projection", 10, seed =>
        {
            // Weeks around the end of daylight saving time in New York, or around its beginning.
            var world = new World(new Random(unchecked(seed * 104_729)), seed % 2 == 0 ? new(2027, 3, 2, 17, 40, 0, TimeSpan.Zero) : Start);
            var projection = new OverviewProjection();
            for (var step = 0; step < 150; step++)
            {
                world.Change();
                // A rebuild may have missed a version of the ledger in between.
                if (world.Random.Next(6) == 0) world.Change();
                // Now and then two requests with different zones, ranges or clocks share one state.
                for (var looks = world.Random.Next(1, 3); looks > 0; looks--)
                {
                    var (query, at) = world.Look();
                    var where = $"seed {seed}, step {step} after {world.Last}, {query.Zone.Id} {query.Hours}h at {at:O}";
                    Same(ReferenceOverviewProjector.Build(query, at, world.FlatCodex(), world.Claude, world.T3, world.Quota, world.Proofs, world.Google),
                        projection.Build(query, at, world.Codex, world.Claude, world.T3, world.Quota, world.Proofs, world.Google), where);
                    Interlocked.Increment(ref compared);
                }
                if (step % 10 == 9) world.CheckLedger($"seed {seed}, step {step} after {world.Last}");
            }
            return Task.CompletedTask;
        });
        Console.WriteLine($"PASS kept days equal a projection from the start ({compared} compared)");
    }

    /// <summary>The whole point: one new response costs the same whether the ledger is a month or a year old.</summary>
    public static Task CostFollowsTheNewRowAsync()
    {
        var month = Cost(days: 30);
        var year = Cost(days: 360);
        Expect(year.Bytes < month.Bytes * 3 / 2 && year.Bytes < 400_000,
            $"One new response allocated {month.Bytes:N0} bytes on a month of usage and {year.Bytes:N0} on a year.");
        Expect(month.Conversations == 1 && year.Conversations == 1,
            $"One new response looked at {month.Conversations} and {year.Conversations} conversations.");
        Console.WriteLine($"PASS one new response costs {month.Bytes:N0} bytes on a month and {year.Bytes:N0} on a year");
        return Task.CompletedTask;

        static (long Bytes, long Conversations) Cost(int days)
        {
            var rows = new Dictionary<string, List<OverviewNativeRow>>();
            var turns = new Dictionary<string, Dictionary<string, OverviewAnchor>>();
            var t3 = new List<OverviewTurn>();
            for (var day = 0; day < days; day++)
                for (var session = 0; session < 12; session++)
                {
                    var name = $"s-{day:D3}-{session}";
                    var from = Start.AddDays(-day).AddHours(-2);
                    rows[name] = Enumerable.Range(0, 25).Select(n => new OverviewNativeRow(from.AddMinutes(n), n % 2 == 0 ? "gpt-6.3-astra" : null, 100 + n, name)).ToList();
                    turns[name] = new() { ["t"] = new(from.AddMinutes(24), rows[name].Sum(row => row.Tokens)) };
                    t3.Add(new("openai", "codex", name, "t", "k" + name, from.AddMinutes(24), null, 5, true));
                }
            var ledger = new OverviewLedger(OverviewUsage.None(Start.AddHours(-48)).Replace(rows, turns, Start.AddHours(-48))) { Complete = true };
            var source = new OverviewT3([.. t3], true);
            var projection = new OverviewProjection();
            var query = new OverviewQuery("bootstrap", TimeZoneInfo.Utc);
            OverviewQuota none = new([], []);
            for (var n = 0; n < 3; n++) projection.Build(query, Start.AddSeconds(n), ledger, OverviewLedger.Missing, source, none);
            var open = ledger.Rows.Where(row => row.Session == "s-000-0").Append(new(Start, "gpt-6.3-astra", 999, "s-000-0")).ToList();
            var looked = projection.ConversationsRead;
            var before = GC.GetAllocatedBytesForCurrentThread();
            var next = new OverviewLedger(ledger.Usage.Replace(new() { ["s-000-0"] = open },
                new() { ["s-000-0"] = new() { ["t"] = new(Start, open.Sum(row => row.Tokens)) } }, Start.AddHours(-48))) { Complete = true };
            var view = projection.Build(query, Start.AddSeconds(5), next, OverviewLedger.Missing, source, none);
            var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            Expect(view.Openai.Usage[^1].Exact == days * 12 * Enumerable.Range(0, 25).Sum(n => 100 + n) + 999, "The new response is missing.");
            return (bytes, projection.ConversationsRead - looked);
        }
    }

    /// <summary>A reader may still hand over plain arrays. Rows it kept are recognized as the same.</summary>
    public static Task PlainArraysAreFollowedAsync()
    {
        var rows = Enumerable.Range(0, 20_000).Select(n => new OverviewNativeRow(Start.AddMinutes(-20_000 + n), null, n, "s" + n % 40)).ToList();
        var first = new OverviewLedger([.. rows], []);
        var days = first.Usage.Days();
        rows[19_000] = rows[19_000] with { Tokens = 7 };
        rows.RemoveAt(18_500);
        rows.Add(new(Start, null, 5, "s1"));
        var second = new OverviewLedger([.. rows], []);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var next = second.Usage.Days(first.Usage);
        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        var full = new OverviewLedger([.. rows], []).Usage.Days();
        foreach (var (from, to) in new[] { (Start.AddDays(-20), Start.AddDays(1)), (Start.AddHours(-30), Start.AddHours(-3)), (Start.AddMinutes(-1_001), Start) })
        {
            var reasons = new HashSet<string>();
            Expect(next.Between(from, to).Native.Value(false, reasons) == full.Between(from, to).Native.Value(false, reasons), "A followed array differs.");
        }
        Expect(next.ToArray().Length == rows.Count && first.Rows.Length == 20_000 && days.ToArray().Length == 20_000, "The earlier ledger was changed.");
        Expect(bytes < 1_500_000, $"Three changed rows of 20,000 allocated {bytes:N0} bytes.");
        // The same row object may stand in an array twice.
        var twice = rows[5];
        var doubled = new OverviewLedger([.. rows, twice, twice], []);
        doubled.Usage.Days(second.Usage);
        var single = new OverviewLedger([.. rows, twice], []);
        Expect(single.Usage.Days(doubled.Usage).ToArray().Length == rows.Count + 1, "A repeated row was removed twice.");
        // Rows read again are other objects with the same content. One of them may go in the next array.
        var reread = new OverviewLedger([.. rows.Select(row => row with { })], []);
        reread.Usage.Days(second.Usage);
        var shorter = new OverviewLedger([.. reread.Rows.Where((_, n) => n != 18_700)], []);
        Expect(shorter.Usage.Days(reread.Usage).ToArray().Length == rows.Count - 1, "A row that was read again could not be removed.");
        // A copy with other rows never shows the days of the original.
        Expect((second with { Complete = true }).Usage == second.Usage && (second with { Rows = [twice] }).Usage.Days().ToArray().Length == 1, "A changed copy kept the old rows.");
        Console.WriteLine($"PASS plain arrays are followed ({bytes:N0} bytes for three rows)");
        return Task.CompletedTask;
    }

    public static Task DeepSeekSlicesAsync()
    {
        var projection = new OverviewProjection();
        var midnight = new DateTimeOffset(2026, 11, 1, 4, 0, 0, TimeSpan.Zero);
        var claude = new OverviewLedger([], [], true)
        {
            DeepSeek = [new(midnight.AddDays(-100), "a", "m", 5, 0, 3), new(midnight, "a", "m", 2, 1, 1),
                new(midnight.AddTicks(-1), "a", "m", 8, 6, 0), new(midnight.AddDays(-1), "b", "m", null, 7, 6)]
        };
        OverviewTurn binding = new("anthropic", "claudeAgent", "a", "t", "id", midnight, "other", 3, true);
        OverviewTurn fallback = new("deepseek", "opencode", "c", "t", "k", midnight.AddHours(-2), "deepseek-test", 2, true)
            { OpenCode = true };
        var source = new OverviewT3([binding, fallback], true)
        {
            OpenCode = new([new(midnight.AddDays(-3), "c", "deepseek-test", 2, 4, 8)], [], true)
        };
        void Compare(DateTimeOffset at, string zone)
        {
            var query = new OverviewQuery("bootstrap", TimeZoneInfo.FindSystemTimeZoneById(zone));
            OverviewQuota none = new([], []);
            Same(ReferenceOverviewProjector.Build(query, at, OverviewLedger.Missing, claude, source, none),
                projection.Build(query, at, OverviewLedger.Missing, claude, source, none), $"{zone} at {at:O}");
        }
        foreach (var ticks in new long[] { -1, 0, 1, TimeSpan.TicksPerHour * 3, -1 })
            foreach (var zone in Zones) Compare(midnight.AddTicks(ticks), zone);
        var saved = (claude, source);
        source = source with { Turns = [binding with { Provider = "other", Instance = "claudeAgent_ollama_1" }, fallback] };
        Compare(midnight.AddHours(4), "UTC");
        source = source with { Turns = [binding, binding with { Conflict = true }, fallback] };
        Compare(midnight.AddHours(4), "UTC");
        source = source with { OpenCode = source.OpenCode with { Covered = ["c"] } };
        Compare(midnight.AddHours(4), "UTC");
        claude = claude with { DeepSeek = [.. claude.DeepSeek, new(midnight.AddDays(-100), "a", "m", OverviewUsageProjector.MaxSafe, 0, 1)] };
        Compare(midnight.AddHours(4), "UTC");
        (claude, source) = saved;
        Compare(midnight.AddHours(4), "UTC");
        var random = new Random(591);
        for (var i = 0; i < 80; i++)
        {
            var at = midnight.AddMinutes(random.Next(-5000, 5000));
            switch (i % 5)
            {
                case 0:
                    claude = claude with { DeepSeek = [.. claude.DeepSeek, new(at.AddDays(-i), "a", "m", i, 1, 3)] };
                    break;
                case 1:
                    source = source with { OpenCode = source.OpenCode with { Rows = [new(at.AddHours(-1), "c", "x", i, null, 2)] } };
                    break;
                case 2:
                    source = source with { Turns = [binding, fallback with { Known = i, Conflict = random.Next(2) == 0 }] };
                    break;
                case 3:
                    claude = claude with { DeepSeek = [.. claude.DeepSeek.Skip(1)] };
                    break;
            }
            Compare(at, Zones[random.Next(Zones.Length)]);
        }
        return Task.CompletedTask;
    }

    public static Task DeepSeekCostAsync()
    {
        var projection = new OverviewProjection();
        var query = new OverviewQuery("bootstrap", TimeZoneInfo.Utc);
        var ledger = new OverviewLedger([], [], true)
        {
            DeepSeek = Enumerable.Range(0, 20_000).Select(i =>
                new DeepSeekReading(Start.AddMinutes(-10 * i), "a", "m", i, 3, 8)).ToArray()
        };
        void Read(int i) => projection.Build(query, Start.AddSeconds(i), OverviewLedger.Missing, ledger,
            new([new("openai", "codex", "s", "t", "k", Start, "codex", i, true)], true), new([], []));
        Read(1);
        Read(2);
        var start = GC.GetAllocatedBytesForCurrentThread();
        Read(3);
        var bytes = GC.GetAllocatedBytesForCurrentThread() - start;
        Expect(bytes < 400_000, $"An unrelated turn allocated {bytes:N0} bytes with 20,000 DeepSeek readings.");
        return Task.CompletedTask;
    }

    private static void Same(OverviewViews expected, OverviewViews actual, string where)
    {
        var a = JsonSerializer.Serialize(expected);
        var b = JsonSerializer.Serialize(actual);
        if (a == b) return;
        var at = a.Zip(b).TakeWhile(pair => pair.First == pair.Second).Count();
        string Around(string text) => text[Math.Max(0, at - 240)..Math.Min(text.Length, at + 160)];
        throw new InvalidOperationException($"{where}: differs at {at}.\nfrom the start {Around(a)}\nkept           {Around(b)}");
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    // Everything the overview reads, as its readers hand it over, together with what is true at the moment.
    private sealed class World
    {
        private sealed record Response(OverviewNativeRow Row, string? Turn);
        private readonly Dictionary<string, List<Response>> _codex = [];
        private readonly HashSet<string> _changed = [];
        private readonly List<(OverviewNativeRow Row, string? Uuid)> _claude = [];
        private readonly List<OverviewNativeRow> _google = [];
        private readonly List<OverviewTurn> _turns = [];
        private readonly List<DeepSeekReading> _deepSeek = [];
        private readonly List<DeepSeekReading> _openCode = [];
        private readonly HashSet<string> _covered = [];
        private bool _codexComplete, _claudeComplete, _googleComplete = true, _t3Complete = true;
        private DateTimeOffset _now, _detail, _named;
        private int _next;

        public Random Random { get; }
        public string Last { get; private set; } = "";
        public OverviewLedger Codex { get; private set; }
        public OverviewLedger Claude { get; private set; } = OverviewLedger.Missing;
        public OverviewLedger Google { get; private set; } = OverviewLedger.Missing;
        public OverviewT3 T3 { get; private set; } = OverviewT3.Missing;
        public OverviewQuota Quota { get; private set; } = new([], []);
        public IReadOnlyList<OverviewAbsence>? Proofs { get; private set; }

        public World(Random random, DateTimeOffset start)
        {
            Random = random;
            (_now, _detail, _named) = (start, start.AddHours(-48), start.AddHours(-48));
            Codex = new(OverviewUsage.None(_detail));
            for (var n = 0; n < 6; n++) { Backfill(); NewTurn(); NewClaude(); }
            PublishCodex();
            PublishClaude();
            PublishT3();
        }

        public (OverviewQuery Query, DateTimeOffset At) Look()
        {
            var (hours, seconds) = Ranges[Random.Next(Ranges.Length)];
            var zone = AnalyticsCalendar.Resolve(Zones[Random.Next(4) == 0 ? Random.Next(Zones.Length) : 0]);
            return (new OverviewQuery("bootstrap", zone, Days: Random.Next(1, 4), Hours: hours, BucketSeconds: seconds),
                _now.AddMilliseconds(-Random.Next(0, 3) * 700));
        }

        public void Change()
        {
            _now += Random.Next(20) switch
            {
                0 => TimeSpan.FromHours(Random.Next(5, 40)), 1 => TimeSpan.FromDays(Random.Next(2, 12)),
                < 8 => TimeSpan.FromMinutes(Random.Next(1, 50)), _ => TimeSpan.FromSeconds(Random.Next(0, 9))
            };
            _changed.Clear();
            var (claude, google, turns, openCode) = (false, false, false, false);
            Last = "";
            for (var n = Random.Next(0, 4); n > 0; n--)
            {
                var what = Random.Next(27);
                Last += " " + what;
                switch (what)
                {
                    case < 4: AddCodex(Session(), Recent()); break;
                    case 4: AddCodex(Session(), Late()); break;
                    case 5: CorrectCodex(); break;
                    case 6: MoveCodex(); break;
                    case 7: RemoveCodex(); break;
                    case 8: Backfill(); break;
                    case 9: _codexComplete = !_codexComplete; break;
                    case < 13: NewClaude(); claude = true; break;
                    case 13: ChangeClaude(); claude = true; break;
                    case 14: RereadClaude(); claude = true; break;
                    case 15: _claudeComplete = !_claudeComplete; claude = true; break;
                    case 16: NewGoogle(); google = true; break;
                    case 17: if (_google.Count > 0) _google.RemoveAt(Random.Next(_google.Count)); google = true; break;
                    case 18: _googleComplete = !_googleComplete; google = true; break;
                    case < 21: NewTurn(); turns = true; break;
                    case < 23: ChangeTurn(); turns = true; break;
                    case 23: if (_turns.Count > 0) _turns.RemoveAt(Random.Next(_turns.Count)); turns = true; break;
                    case 24: NewDeepSeek(); claude = turns = true; break;
                    case 25: NewOpenCode(Random.Next(4) == 0 ? Late() : Recent()); openCode = true; break;
                    default: Prove(); break;
                }
            }
            PublishCodex();
            if (claude) PublishClaude();
            if (google) Google = new([.. _google], [], _googleComplete);
            if (turns) PublishT3();
            // OpenCode has a database of its own, which moves while no turn and no other ledger does.
            else if (openCode) T3 = T3 with { OpenCode = OpenCode() };
            Quota = new([], [Line("openai"), Line("anthropic")]);
        }

        /// <summary>The Codex ledger as a full read would return it now.</summary>
        public OverviewLedger FlatCodex() => new(
            _codex.Values.SelectMany(rows => rows).Select(response => Shown(response.Row)).ToArray(), Anchors(_codex.SelectMany(pair => pair.Value)), _codexComplete);

        public void CheckLedger(string where)
        {
            var full = FlatCodex();
            static IEnumerable<string> Rows(OverviewLedger ledger) => ledger.Rows.Select(row => row.ToString()).Order(StringComparer.Ordinal);
            Expect(Rows(Codex).SequenceEqual(Rows(full)), where + ": the kept rows are not the ledger's.");
            Expect(Codex.Anchors.Count == full.Anchors.Count && full.Anchors.All(pair => Codex.Anchors.GetValueOrDefault(pair.Key) == pair.Value),
                where + ": the kept turns are not the ledger's.");
        }

        private OverviewNativeRow Shown(OverviewNativeRow row) => row.At < _detail && row.Model is not null ? row with { Model = null } : row;

        private static Dictionary<(string Session, string Turn), OverviewAnchor> Anchors(IEnumerable<Response> responses)
        {
            var anchors = new Dictionary<(string Session, string Turn), OverviewAnchor>();
            foreach (var (row, turn) in responses)
            {
                if (string.IsNullOrEmpty(row.Session) || turn is null) continue;
                var known = anchors.GetValueOrDefault((row.Session, turn));
                anchors[(row.Session, turn)] = new(known is not null && known.At > row.At ? known.At : row.At, (known?.Tokens ?? 0) + row.Tokens);
            }
            return anchors;
        }

        private void PublishCodex()
        {
            _detail = _now.AddHours(-48);
            // Once in a while everything is read again, as after a long pause.
            var whole = Random.Next(25) == 0;
            var sessions = whole ? _codex.Keys.ToHashSet() : [.. _changed];
            if (!whole && sessions.Count == 0) { Codex = Codex with { Complete = _codexComplete }; _detail = _named; return; }
            var rows = sessions.ToDictionary(session => session, session => (_codex.GetValueOrDefault(session) ?? []).Select(response => Shown(response.Row)).ToList());
            var turns = Anchors(sessions.SelectMany(session => _codex.GetValueOrDefault(session) ?? [])).GroupBy(pair => pair.Key.Session)
                .ToDictionary(group => group.Key, group => group.ToDictionary(pair => pair.Key.Turn, pair => pair.Value));
            Codex = new((whole ? OverviewUsage.None(_detail) : Codex.Usage).Replace(rows, turns, _detail)) { Complete = _codexComplete };
            _named = _detail;
        }

        private void PublishClaude()
        {
            _claude.Sort((a, b) => a.Row.At.CompareTo(b.Row.At));
            var anchors = new Dictionary<(string Session, string Turn), OverviewAnchor>();
            var reached = new Dictionary<string, decimal>();
            foreach (var (row, uuid) in _claude)
            {
                if (row.Sidechain || row.Session is null) continue;
                var total = reached[row.Session] = reached.GetValueOrDefault(row.Session) + row.Tokens;
                if (uuid is not null) anchors[(row.Session, uuid)] = new(row.At, total);
            }
            Claude = new([.. _claude.Select(entry => entry.Row)], anchors, _claudeComplete) { DeepSeek = [.. _deepSeek] };
        }

        private void PublishT3()
        {
            // The service publishes its turns in this order, some of them as new but equal objects.
            var turns = _turns.OrderBy(turn => turn.Identity, StringComparer.Ordinal).ThenBy(turn => turn.At)
                .Select(turn => Random.Next(9) == 0 ? turn with { } : turn).ToArray();
            T3 = new(turns, _t3Complete = Random.Next(12) == 0 ? !_t3Complete : _t3Complete)
                { OpenCode = OpenCode() };
        }

        private DeepSeekSource OpenCode() => new([.. _openCode], [.. _covered], Random.Next(5) != 0);

        // Rows without a session are kept under "".
        private static string? Owner(string session) => session.Length == 0 ? null : session;
        private string Session() => _codex.Count > 0 && Random.Next(5) != 0 ? _codex.Keys.ElementAt(Random.Next(_codex.Count))
            : Random.Next(12) == 0 ? "" : "codex-" + ++_next;
        private DateTimeOffset Recent() => _now.AddSeconds(-Random.Next(0, 400));
        private DateTimeOffset Late() => _now.AddMinutes(-Random.Next(0, 100 * 24 * 60));
        private decimal Tokens() => Random.Next(60) switch { 0 => OverviewUsageProjector.MaxSafe, 1 => OverviewUsageProjector.MaxSafe + 1m, 2 => -5, 3 => 0, _ => Random.Next(1, 400_000) };
        private string? Model() => Models[Random.Next(Models.Length)];
        private string? TurnName() => Random.Next(4) == 0 ? null : "t" + Random.Next(6);

        private void AddCodex(string session, DateTimeOffset at)
        {
            if (!_codex.TryGetValue(session, out var rows)) _codex.Add(session, rows = []);
            rows.Add(new(new(at, Model(), Tokens(), Owner(session), Estimated: Random.Next(6) == 0), TurnName()));
            _changed.Add(session);
        }

        private void Backfill()
        {
            var session = Session();
            for (var n = Random.Next(5, 60); n > 0; n--) AddCodex(session, Late());
        }

        private void CorrectCodex()
        {
            if (_codex.Count == 0) return;
            var session = _codex.Keys.ElementAt(Random.Next(_codex.Count));
            var rows = _codex[session];
            var n = Random.Next(rows.Count);
            rows[n] = Random.Next(4) switch
            {
                0 => rows[n] with { Row = rows[n].Row with { Tokens = Tokens() } },
                1 => rows[n] with { Row = rows[n].Row with { Model = Model() } },
                2 => rows[n] with { Row = rows[n].Row with { At = Late() } },
                _ => rows[n] with { Turn = TurnName() }
            };
            _changed.Add(session);
        }

        private void MoveCodex()
        {
            if (_codex.Count < 2) return;
            var from = _codex.Keys.ElementAt(Random.Next(_codex.Count));
            var to = _codex.Keys.ElementAt(Random.Next(_codex.Count));
            var n = Random.Next(_codex[from].Count);
            var response = _codex[from][n];
            _codex[from].RemoveAt(n);
            _codex[to].Add(response with { Row = response.Row with { Session = Owner(to) } });
            if (_codex[from].Count == 0) _codex.Remove(from);
            _changed.UnionWith([from, to]);
        }

        private void RemoveCodex()
        {
            if (_codex.Count == 0) return;
            var session = _codex.Keys.ElementAt(Random.Next(_codex.Count));
            if (Random.Next(3) == 0) _codex.Remove(session);
            else
            {
                _codex[session].RemoveAt(Random.Next(_codex[session].Count));
                if (_codex[session].Count == 0) _codex.Remove(session);
            }
            _changed.Add(session);
        }

        private void NewClaude()
        {
            var session = _claude.Count > 0 && Random.Next(4) != 0 ? _claude[Random.Next(_claude.Count)].Row.Session : Random.Next(9) == 0 ? null : "claude-" + ++_next;
            for (var n = Random.Next(1, 8); n > 0; n--)
                _claude.Add((new(Random.Next(6) == 0 ? Late() : Recent(), Model(), Tokens(), session, Random.Next(5) == 0), Random.Next(5) == 0 ? null : "u" + ++_next));
        }

        private void ChangeClaude()
        {
            if (_claude.Count == 0) return;
            var n = Random.Next(_claude.Count);
            if (Random.Next(3) == 0) _claude.RemoveAt(n);
            else _claude[n] = _claude[n] with { Row = _claude[n].Row with { Tokens = Tokens(), Model = Model() } };
        }

        private void RereadClaude()
        {
            for (var n = 0; n < _claude.Count; n++) _claude[n] = _claude[n] with { Row = _claude[n].Row with { } };
        }

        private void NewGoogle() => _google.Add(new(Random.Next(5) == 0 ? Late() : Recent(), "gemini-4-neon", Random.Next(1, 90_000),
            Random.Next(6) == 0 ? null : "google-" + Random.Next(6)));

        private void NewDeepSeek()
        {
            var at = Random.Next(4) == 0 ? Late() : Recent();
            if (Random.Next(2) == 0) _deepSeek.Add(new(at, "claude-ds-" + Random.Next(4), "DeepSeek", Random.Next(1, 5000), Random.Next(1, 5000), Random.Next(1, 5000)));
            else NewOpenCode(at);
            if (Random.Next(3) == 0) _covered.Add("go-" + Random.Next(4));
        }

        private void NewOpenCode(DateTimeOffset at)
        {
            decimal? Part() => Random.Next(7) == 0 ? null : Random.Next(1, 5000);
            _openCode.Add(new(at, "go-" + Random.Next(4), "DeepSeek", Part(), Part(), Part()));
        }

        private void NewTurn()
        {
            var provider = Random.Next(10) switch { < 4 => "openai", < 7 => "anthropic", < 9 => "google", _ => "deepseek" };
            var session = Random.Next(8) == 0 ? (Random.Next(2) == 0 ? null : " ") : provider switch
            {
                "openai" => Random.Next(4) == 0 ? "absent-" + Random.Next(3) : Session(),
                "anthropic" => _claude.Count > 0 && Random.Next(4) != 0 ? _claude[Random.Next(_claude.Count)].Row.Session : "absent-" + Random.Next(3),
                "google" => "google-" + Random.Next(8),
                _ => Random.Next(2) == 0 ? "claude-ds-" + Random.Next(5) : "go-" + Random.Next(5)
            };
            var turn = Random.Next(8) == 0 ? null : provider == "anthropic" && _claude.Count > 0 ? _claude[Random.Next(_claude.Count)].Uuid : "t" + Random.Next(6);
            var at = Random.Next(5) == 0 ? Late() : Recent();
            _turns.Add(new(provider, Random.Next(9) == 0 ? null : provider == "deepseek" ? "opencode" : "i" + Random.Next(2), session, turn,
                Random.Next(12) == 0 ? "" : $"id-{Random.Next(1_000_000):D6}-{++_next}", Random.Next(40) == 0 ? null : at, Model(),
                Random.Next(8) == 0 ? null : Tokens(), Random.Next(4) != 0, Random.Next(12) == 0, 5, 6, 7, at.AddMinutes(-Random.Next(0, 300)))
                { OpenCode = provider == "deepseek" && Random.Next(2) == 0 });
        }

        private void ChangeTurn()
        {
            if (_turns.Count == 0) return;
            var n = Random.Next(_turns.Count);
            _turns[n] = Random.Next(5) switch
            {
                0 => _turns[n] with { Complete = !_turns[n].Complete }, 1 => _turns[n] with { Known = Tokens() },
                2 => _turns[n] with { At = Recent() }, 3 => _turns[n] with { Conflict = !_turns[n].Conflict },
                _ => _turns[n] with { Model = Model() }
            };
        }

        private void Prove()
        {
            if (Random.Next(3) == 0) { Proofs = null; return; }
            Proofs = _turns.Where(turn => turn is { Session: not null, Instance: not null } && Random.Next(2) == 0)
                .Select(turn => new OverviewAbsence(turn.Provider, turn.Instance!, turn.Session!, _now, _now, true, Random.Next(5) != 0)).ToArray();
        }

        private OverviewLine Line(string provider)
        {
            var reset = _now.AddMinutes(Random.Next(-200, 200));
            return new(provider, "scope", "pool", Enumerable.Range(0, 15).Select(n => new OverviewPoint(_now.AddMinutes(-Random.Next(0, 3000)), n,
                Random.Next(4) == 0 ? null : reset.AddMinutes(Random.Next(2) * 90), Random.Next(6) == 0 ? "gap" : null)).ToArray(), []);
        }
    }
}
