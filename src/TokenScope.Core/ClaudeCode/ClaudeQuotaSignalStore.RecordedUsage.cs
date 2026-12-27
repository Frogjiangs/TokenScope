using Microsoft.Data.Sqlite;
using TokenScope.Core.ClaudeCode.Forecast;

namespace TokenScope.Core.ClaudeCode;

public sealed partial class ClaudeQuotaSignalStore
{
    /// <summary>What the last day's usage of an account is added up from.</summary>
    internal sealed record UsageEvidence(IReadOnlyList<ClaudePerson> People, IReadOnlyList<ClaudeSideFact> Side,
        IReadOnlyList<ClaudeCharge> Calls, IReadOnlyList<ClaudeObservation> Observations);

    /// <summary>
    /// The evidence <see cref="ReadUsageAsync"/> reads, in memory beside the ledger of <see cref="ClaudePageBook"/>: the
    /// responses, quota readings, logins and side calls of the last day. A response is read again when something about it
    /// is new. A login, a plan or a reading says nothing about the time before it: from there on, evidence is read again.
    /// </summary>
    /// <remarks>
    /// A question leaves out what was recorded after the moment it is about. Everything stored counts here, which is the
    /// same for a moment later than all of it. <see cref="At"/> has no answer to another one.
    /// </remarks>
    internal sealed class RecordedUsage
    {
        // An hour more than is asked for, for a clock that is set back a little.
        private static readonly TimeSpan Kept = TimeSpan.FromHours(25);

        /// <param name="Last">The numbers it was stored with last.</param>
        private sealed record Response(long Number, string? Session, ClaudeUsageFact Last, ClaudeCharge Charge);

        // A file whose segments as they come decide who owns these responses, and those of them that have not begun.
        private sealed record Owners(HashSet<long> Responses, List<long> Waiting);

        /// <param name="recorded">The latest of the moments a row is left out before.</param>
        /// <param name="signal">The key of the quota observation it is about.</param>
        private sealed class Table(int most, string name, string recorded, string columns, string signal = "NULL")
        {
            public string Latest => $"SELECT MAX({recorded}) FROM {name} AS t;";
            public ClaudeTableTail Tail { get; } = new(most, $"""
                SELECT t.rowid, {Quoted(columns)}, {recorded}, about.observed_at, about.source = '{ClaudeQuotaSources.ClaudeConfigProfile}'
                FROM {name} AS t LEFT JOIN cc_quota_observations AS about ON about.observation_key = {signal}
                """, "t.rowid");
        }

        private readonly NativeBindings _bindings;
        private readonly int _most;
        private readonly ClaudeTableTail _copies, _sources, _segments;
        private readonly Table _links, _observations;
        private readonly Table[] _signs;

        private readonly Dictionary<long, Response> _responses = [];
        private readonly Dictionary<string, Owners> _open = new(StringComparer.Ordinal);
        // By directory in the order of time, from the last one before the period on.
        private readonly Dictionary<string, List<ClaudeIdentityLink>> _signedIn = new(StringComparer.Ordinal);
        // The quota observations of the period, whatever came of them.
        private readonly List<(DateTimeOffset At, long Number)> _signals = [];
        private readonly ClaudeLogins _logins = new([], []);
        private List<ClaudePlanFact> _plans = [];
        private List<ClaudeObservation> _readings = [];
        private Dictionary<string, string> _sideSessions = [];
        private ClaudeSnapshot _facts = null!;
        private (ClaudeCharge[] Calls, ClaudeObservation[] Readings)? _ordered;
        private string? _labels, _roots, _began;
        private DateTimeOffset _from;
        // As it is written. That is how a question compares it.
        private string _latest = "";

        private RecordedUsage(NativeBindings bindings, DateTimeOffset now, int most)
        {
            // With the number of the response each row is about.
            ClaudeTableTail About(string table, string columns) => new(most, $"""
                SELECT t.rowid, {Quoted(columns)}, messages.rowid FROM {table} AS t LEFT JOIN cc_messages AS messages ON messages.message_key = t.message_key
                """, "t.rowid");
            (_bindings, _most, _from) = (bindings, most, Milliseconds(now - Kept));
            _copies = About("cc_message_observations", "message_key source_path model input_tokens output_tokens cache_write_5m_tokens "
                + "cache_write_1h_tokens cache_read_tokens web_search_requests origin first_seen_at accepted");
            _sources = About("cc_message_sources", "message_key source_path");
            _segments = new(most, $"SELECT t.rowid, {Quoted("path seq root_path session_id owner_account owner_organization recorded_at")}, "
                + "t.path, t.starts_at, t.recorded_at FROM cc_owner_segments AS t", "t.rowid");
            _links = new(most, "claude_instance_account_links", "MAX(t.at, t.recorded_at)", "instance at account_key org_key action evidence "
                + "rule_version recorded_at");
            _observations = new(most, "cc_quota_observations", "MAX(t.observed_at, t.ingested_at)", "observation_key source instance observed_at "
                + "ingested_at plan_type rate_limit_tier event_status event_limit_type account_check extra_json", "t.observation_key");
            _signs =
            [
                new(most, "cc_quota_readings", "NULL", "reading_key observation_key limit_scope scope_model used_percent resets_at_raw "
                    + "resets_at is_active resolution_points rounding extra_json window_status", "t.observation_key"),
                new(most, "claude_signal_decisions", "t.recorded_at", "event_key account_key org_key reason recorded_at", "t.event_key"),
                new(most, "cc_side_calls", "MAX(t.observed_at, IFNULL(t.recorded_at, ''))", "call_key session_key observed_at plugin source "
                    + "model recorded_at")
            ];
        }

        private static DateTimeOffset Milliseconds(DateTimeOffset at) =>
            new(at.UtcTicks - at.UtcTicks % TimeSpan.TicksPerMillisecond, TimeSpan.Zero);

        private static string Quoted(string columns) => string.Join(" || ' ' || ", columns.Split(' ').Select(static column => $"quote(t.{column})"));
        private static string? Text(SqliteDataReader row, int column) => row.IsDBNull(column) ? null : row.GetString(column);

        /// <summary>All of the last day. Null when changes of the quota evidence could go unnoticed.</summary>
        public static async Task<RecordedUsage?> ReadAsync(ClaudeOverviewBook.Pass pass, NativeBindings bindings, DateTimeOffset now,
            int most)
        {
            await using (var command = pass.Database.CreateCommand())
            {
                command.Transaction = pass.Transaction;
                if (!await ClaudePageGuards.HasQuotaAsync(command, pass.Token)) return null;
            }
            var usage = new RecordedUsage(bindings, now, most);
            await usage._copies.SkipAsync(pass);
            await usage._sources.SkipAsync(pass);
            await usage._segments.SkipAsync(pass, usage.Began);
            foreach (var table in usage._signs.Append(usage._links).Append(usage._observations))
            {
                await table.Tail.SkipAsync(pass);
                usage.Recorded(await TextAsync(pass, table.Latest));
            }
            usage.Recorded(await TextAsync(pass, "SELECT MAX(first_seen_at) FROM cc_instance_roots;"));
            usage._labels = await LabelsAsync(pass);
            usage._roots = await RootsAsync(pass);
            usage.SignIn(await usage.Read(pass).LinksAsync(pass.Token));
            await using (var reader = await pass.AskAsync("SELECT rowid, observed_at FROM cc_quota_observations WHERE observed_at >= $1;",
                ClaudeQuotaSignalKeys.Format(usage._from)))
                while (await reader.ReadAsync(pass.Token)) usage._signals.Add((ClaudeQuotaSignalKeys.ParseTime(reader.GetString(1)), reader.GetInt64(0)));
            await usage.ReadEvidenceAsync(pass, null);
            await usage.ReadResponsesAsync(pass, null);
            usage.Forget(usage._from);
            return usage;
        }

        /// <summary>What the last follow has read.</summary>
        public int Rows { get; private set; }

        public bool IsFor(NativeBindings bindings, DateTimeOffset now) => Reaches(now) && (ReferenceEquals(_bindings, bindings)
            || _bindings.Logins.SequenceEqual(bindings.Logins) && _bindings.Identities.SameAs(bindings.Identities));

        private bool Reaches(DateTimeOffset now) => Milliseconds(now.AddHours(-24)) >= _from;

        /// <summary>
        /// Reads what is new, and these responses. False when something has changed that only another read of all can tell.
        /// </summary>
        public async Task<bool> FollowAsync(ClaudeOverviewBook.Pass pass, IEnumerable<long> changed, DateTimeOffset now)
        {
            var again = changed.ToHashSet();
            bool About(SqliteDataReader row)
            {
                if (!row.IsDBNull(2)) again.Add(row.GetInt64(2));
                return true;
            }
            // A response belongs to the last segment that had begun by then.
            void Begins(Owners owners, string at) => again.UnionWith(owners.Responses.Where(number =>
                _responses.TryGetValue(number, out var response) && response.Charge.At >= ClaudeQuotaSignalKeys.ParseTime(at)));
            bool Segment(SqliteDataReader row)
            {
                if (_open.TryGetValue(row.GetString(2), out var owners))
                {
                    if (row.IsDBNull(3)) owners.Waiting.Add(row.GetInt64(0));
                    else Begins(owners, row.GetString(3));
                }
                _began = null;
                return Began(row) && Recorded(row.GetString(4));
            }
            // What is said about a file may change, also in the last row.
            if (!await _copies.ReadAsync(pass, About) || !await _sources.ReadAsync(pass, About, About)
                || !await _segments.ReadAsync(pass, Segment, Began)) return false;
            foreach (var owners in _open.Values)
                foreach (var number in owners.Waiting.ToArray())
                    if (await pass.Command("SELECT starts_at FROM cc_owner_segments WHERE rowid = $1;", number).ExecuteScalarAsync(pass.Token) is string at)
                    {
                        owners.Waiting.Remove(number);
                        Begins(owners, at);
                    }

            // From when on there is something to read again, and whether that may be another login or plan.
            DateTimeOffset? since = null;
            bool Sign(SqliteDataReader row)
            {
                Recorded(Text(row, 2));
                if (Text(row, 3) is not { } time) return true;
                var at = ClaudeQuotaSignalKeys.ParseTime(time);
                // An older reading is of no interest. An older plan may still be the present one.
                if (at < _from) return row.GetInt64(4) == 0;
                if (since is null || at < since) since = at;
                return true;
            }
            bool Observation(SqliteDataReader row)
            {
                if (!Sign(row)) return false;
                if (ClaudeQuotaSignalKeys.ParseTime(row.GetString(3)) is var at && at >= _from) _signals.Add((at, row.GetInt64(0)));
                return true;
            }
            var last = _links.Tail.Last;
            if (!await _links.Tail.ReadAsync(pass, Sign) || !await _observations.Tail.ReadAsync(pass, Observation)) return false;
            foreach (var table in _signs) if (!await table.Tail.ReadAsync(pass, Sign)) return false;
            if (await RootsAsync(pass) != _roots) return false;
            var links = _links.Tail.New > 0 ? await Read(pass).LinksAsync(pass.Token, last) : [];
            if (!SignIn(links)) return false;
            // The plans told before the period are not read again one by one.
            if (links.Exists(link => link.At < _from)) return false;
            foreach (var link in links) if (since is null || link.At < since) since = link.At;

            var labels = await LabelsAsync(pass);
            if (labels != _labels || since is not null || _links.Tail.New + _observations.Tail.New + _signs.Sum(static table => table.Tail.New) > 0)
            {
                _labels = labels;
                if (await ReadEvidenceAsync(pass, since ?? DateTimeOffset.MaxValue) || links.Count > 0)
                    again.UnionWith(_responses.Where(response => response.Value.Charge.At >= since).Select(static response => response.Key));
            }
            Rows = again.Count + _copies.Rows + _sources.Rows + _segments.Rows + _links.Tail.Rows + _observations.Tail.Rows
                + _signs.Sum(static table => table.Tail.Rows);
            if (again.Count > _most) return false;
            await ReadResponsesAsync(pass, again);
            if (now - Kept - TimeSpan.FromHours(1) > _from) Forget(Milliseconds(now - Kept));
            return true;
        }

        private void Forget(DateTimeOffset before)
        {
            _from = before;
            Remove(_responses.Where(response => response.Value.Charge.At < before).Select(static response => response.Key).ToHashSet());
            _signals.RemoveAll(signal => signal.At < before);
            _readings.RemoveAll(reading => reading.Fact.At < before);
            _logins.Forget(before);
            foreach (var directory in _signedIn.Values)
                if (directory.FindLast(link => link.At <= before) is { } last) directory.RemoveAll(link => link.At < last.At);
            _ordered = null;
        }

        private void Remove(HashSet<long> numbers)
        {
            foreach (var number in numbers) _responses.Remove(number);
            foreach (var (path, owners) in _open.ToArray())
            {
                owners.Responses.ExceptWith(numbers);
                if (owners.Responses.Count == 0) _open.Remove(path);
            }
        }

        // False when one of them is not later than all there are of its directory.
        private bool SignIn(List<ClaudeIdentityLink> links)
        {
            if (!_logins.Continue(links)) return false;
            foreach (var link in links)
            {
                if (!_signedIn.TryGetValue(link.Instance, out var directory)) _signedIn.Add(link.Instance, directory = []);
                directory.Add(link);
            }
            return true;
        }

        // Nothing but a look at it tells of another start of the last segment. Any other one changes the epoch of the guards.
        private bool Began(SqliteDataReader row)
        {
            var at = Text(row, 3);
            if (_began is not null && at != _began) return false;
            _began = at;
            return true;
        }

        private bool Recorded(string? time)
        {
            if (string.CompareOrdinal(time, _latest) > 0) _latest = time!;
            return true;
        }

        private void Recorded(DateTimeOffset? time)
        {
            if (time is { } at) Recorded(ClaudeQuotaSignalKeys.Format(at));
        }

        private static async Task<string?> TextAsync(ClaudeOverviewBook.Pass pass, string sql) =>
            await pass.Command(sql).ExecuteScalarAsync(pass.Token) as string;

        private static Task<string?> LabelsAsync(ClaudeOverviewBook.Pass pass) =>
            TextAsync(pass, "SELECT value FROM cc_meta WHERE key='setting.desktop_account_labels';");

        private static Task<string?> RootsAsync(ClaudeOverviewBook.Pass pass) => TextAsync(pass,
            "SELECT GROUP_CONCAT(quote(root_path) || quote(first_seen_at) || quote(instance_ids)) FROM cc_instance_roots;");

        private async Task<Owners> OwnersAsync(ClaudeOverviewBook.Pass pass, string path)
        {
            var owners = new Owners([], []);
            await using var reader = await pass.AskAsync("SELECT rowid, starts_at IS NULL, recorded_at FROM cc_owner_segments WHERE path = $1;", path);
            while (await reader.ReadAsync(pass.Token))
            {
                if (reader.GetBoolean(1)) owners.Waiting.Add(reader.GetInt64(0));
                Recorded(reader.GetString(2));
            }
            return owners;
        }

        private NativeRead Read(ClaudeOverviewBook.Pass pass, IReadOnlyCollection<long>? only = null, IReadOnlyCollection<long>? signals = null) =>
            new(pass.Database, pass.Transaction, DateTimeOffset.MaxValue, DateTimeOffset.MaxValue, _bindings.Identities, _from, only, signals);

        // The evidence from this moment on, or all of it. True when the plans are not what they were.
        private async Task<bool> ReadEvidenceAsync(ClaudeOverviewBook.Pass pass, DateTimeOffset? since)
        {
            var read = since is null ? Read(pass)
                : Read(pass, signals: [.. _signals.Where(signal => signal.At >= since).Select(static signal => signal.Number)]);
            var links = _signedIn.Values.SelectMany(static directory => directory).ToList();
            var bridges = await read.BridgesAsync(links, _bindings.Logins, pass.Token);
            var (plans, readings) = await read.SignalsAsync(links, pass.Token);
            plans = [.. _plans.Where(plan => plan.At < since), .. plans];
            var others = !plans.SequenceEqual(_plans);
            if (others) _logins.SetPlans(_plans = plans);
            var side = await read.SideAsync(true, pass.Token);
            _facts = new(new(DateTimeOffset.MaxValue, DateTimeOffset.MaxValue)
            {
                Live = true, Bridges = bridges, Readings = readings, SideCalls = side.ConvertAll(static call => call.Fact)
            }, pass.Token, _logins);
            _readings = [.. _readings.Where(reading => reading.Fact.At < since), .. _facts.Observations];
            _sideSessions = side.ToDictionary(static call => call.Fact.Key, static call => call.Session, StringComparer.Ordinal);
            _ordered = null;
            return others;
        }

        private async Task ReadResponsesAsync(ClaudeOverviewBook.Pass pass, HashSet<long>? only)
        {
            if (only is { Count: 0 }) return;
            var read = Read(pass, only);
            var (calls, decisions, charges, main) = await read.ResponsesAsync(pass.Token);
            if (only is not null) Remove(only);
            var callsOf = calls.ToLookup(static call => call.Key, StringComparer.Ordinal);
            var decisionsOf = decisions.ToLookup(static decision => decision.ChargeKey, StringComparer.Ordinal);
            var sessions = main.SelectMany(static part => part.Value.Select(call => (call.Key, Session: part.Key)))
                .ToDictionary(static call => call.Key, static call => call.Session, StringComparer.Ordinal);
            foreach (var (number, key) in charges)
            {
                var (used, decided) = (callsOf[key].ToArray(), decisionsOf[key].ToArray());
                foreach (var decision in decided) Recorded(decision.DecidedAt);
                if (used.Length == 0) continue;
                foreach (var call in used)
                {
                    Recorded(call.RecordedAt);
                    Recorded(ClaudeModelPricing.ReferenceFor(call.Model).RecordedAt);
                }
                _responses[number] = new(number, sessions.GetValueOrDefault(key), used[^1], _facts.Materialize(used, decided));
            }
            foreach (var (number, recorded, path) in await read.OwnerSourcesAsync(pass.Token))
            {
                Recorded(recorded);
                if (path is null) continue;
                if (!_open.TryGetValue(path, out var owners)) _open.Add(path, owners = await OwnersAsync(pass, path));
                owners.Responses.Add(number);
            }
            _ordered = null;
        }

        /// <summary>
        /// What there is to know at this moment. Null when some of it was not recorded yet, or is no longer kept.
        /// </summary>
        public UsageEvidence? At(DateTimeOffset now)
        {
            if (!Reaches(now) || string.CompareOrdinal(ClaudeQuotaSignalKeys.Format(now), _latest) <= 0) return null;
            var from = now.AddHours(-24);
            _ordered ??= ([.. _responses.Values.Select(static response => response.Charge)
                    .OrderBy(static charge => charge.At).ThenBy(static charge => charge.Key, StringComparer.Ordinal)],
                [.. _readings.OrderBy(static reading => reading.Visible).ThenBy(static reading => reading.Fact.RecordedAt)
                    .ThenBy(static reading => reading.Fact.Key, StringComparer.Ordinal)]);
            var side = _facts.Side.Where(call => call.At >= from && call.At < now).ToArray();
            if (side.Any(static call => call is { Kind: "keep-warm", AccountKey: not null, OrgKey: not null }))
            {
                // What the conversation had sent before is only looked for in the same day.
                var main = _responses.Values.Where(response => response.Session is not null && response.Charge.At >= Milliseconds(from)
                        && response.Charge.At <= now)
                    .OrderBy(static response => response.Charge.At).ThenBy(static response => response.Number)
                    .GroupBy(static response => response.Session!, StringComparer.Ordinal)
                    .ToDictionary(static group => group.Key, static group => group.Select(static response => response.Last).ToList(), StringComparer.Ordinal);
                side = Array.ConvertAll(side, call => NativeRead.Estimated(call, main.GetValueOrDefault(_sideSessions[call.Key])));
            }
            return new(_facts.PeopleAt(now), side, _ordered.Value.Calls, _ordered.Value.Readings);
        }
    }
}
