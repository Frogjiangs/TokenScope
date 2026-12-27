using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Hosting;
using TokenScope.Core.Storage;

namespace TokenScope.Core.T3Code;

internal readonly record struct AgPoolIdentity(string Label, string? Group, int? Seconds)
{
    public string Mapping => Group is null ? "t3_cache_label" : "t3_cache_group_label";
}

internal sealed record AgCacheWindow(AgPoolIdentity Pool, double? Used, DateTimeOffset? Reset)
{
    internal bool GeminiById { get; init; }
    public string Status => Used.HasValue ? "observed" : "missing";
}

internal sealed record AgCacheInstance(string Id, DateTimeOffset? CheckedAt,
    IReadOnlyList<AgCacheWindow> Windows, IReadOnlyList<string> Reasons);

internal sealed record AgCacheSource(string Slot, string? Error, IReadOnlyList<AgCacheInstance> Instances);
internal sealed record AgCachePoll(IReadOnlyList<AgCacheSource> Sources, IReadOnlyList<string> Reasons);

internal sealed record AgPoint(DateTimeOffset CheckedAt, DateTimeOffset? ResetAt,
    double? UsedPercent, double? RemainingPercent, string State);
internal sealed record AgEdge(DateTimeOffset From, DateTimeOffset To, string Kind, double? DeltaPoints);
internal sealed record AgPool(string PoolKey, string PoolName, string? GroupName, int? WindowSeconds,
    string MappingSource, AgPoint? Current, AgPoint[] History, AgEdge[] Transitions, string[] Reasons)
{
    /// <summary>The last reading with a number, however old it is.</summary>
    internal AgPoint? Last { get; init; }

    [JsonPropertyName("fullTokens")]
    public long? Full => null;

    [JsonPropertyName("remainingTokens")]
    public long? Remaining => null;
}
internal sealed record AgInstance(string InstanceKey, string State, string[] Reasons, AgPool[] Pools)
{
    /// <summary>The same after a start and in every scope. It is never sent anywhere.</summary>
    internal string? Owner { get; init; }
}
internal sealed record AgView(AgInstance[] Instances, DateTimeOffset? ValidUntil, string Coverage, string[] Reasons);

internal sealed class AntigravityObservationStore(string directory, ISnapshotRevisionTracker? tracker = null)
{
    internal static readonly TimeSpan Freshness = TimeSpan.FromMinutes(17);
    private static readonly TimeSpan ResetJitter = TimeSpan.FromSeconds(120);
    private readonly object _gate = new();
    private readonly HashSet<string> _initialized = new(StringComparer.Ordinal);
    private AgCacheSource[] _sources = [];
    private string[] _reasons = [];
    private bool _polled;
    private long _viewVersion;

    internal static string SourceSlot(string absoluteRoot)
    {
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(absoluteRoot));
        if (OperatingSystem.IsWindows()) path = path.Replace('/', '\\').ToUpperInvariant();
        return Digest(path);
    }

    private static string Digest(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    internal string DatabasePath(string slot) => Path.Combine(directory, slot + ".db");

    internal (bool Polled, long Version) State
    {
        get { lock (_gate) return (_polled, _viewVersion); }
    }

    internal void Apply(AgCachePoll poll, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var changed = false;
            var next = new List<AgCacheSource>();
            foreach (var source in poll.Sources.OrderBy(s => s.Slot, StringComparer.Ordinal))
            {
                if (source.Error is { } error)
                {
                    var previous = _sources.FirstOrDefault(s => s.Slot == source.Slot);
                    next.Add(source with
                    {
                        Instances = error == "settings_missing" || previous is null
                            ? [] : previous.Instances.Select(row => row with { Windows = [], Reasons = [error] }).ToArray()
                    });
                    continue;
                }

                try
                {
                    if (source.Instances.Any(i => i.Windows.Count != 0))
                        changed |= Append(source);
                    next.Add(source);
                }
                catch (Exception e) when (IsStorageFailure(e))
                {
                    // Only a fixed reason crosses the boundary; SQLite and I/O errors can contain paths.
                    next.Add(source with
                    {
                        Error = "write_failed",
                        Instances = source.Instances.Select(i => i with
                        {
                            Windows = [],
                            Reasons = [.. i.Reasons, "write_failed"]
                        }).ToArray()
                    });
                }
            }

            var incoming = next.ToArray();
            var scopeChanged = _polled && !Scope(_sources).SequenceEqual(Scope(incoming));
            if (changed || scopeChanged)
                tracker?.Advance(changed ? SnapshotSource.Ag : SnapshotSource.None, scopeChanged, SnapshotSource.Ag);

            if (changed || !_polled || !_reasons.SequenceEqual(poll.Reasons) || !SameView(_sources, incoming))
                _viewVersion++;
            _sources = incoming;
            _reasons = [.. poll.Reasons];
            _polled = true;
        }
    }

    private static IEnumerable<(string Slot, string Id)> Scope(IEnumerable<AgCacheSource> sources) =>
        sources.SelectMany(s => s.Instances.OrderBy(i => i.Id, StringComparer.Ordinal).Select(i => (s.Slot, i.Id)));

    private static string PublicKey(string bootId, long scopeEpoch, string slot, string id) =>
        Digest($"instance:{bootId}:{scopeEpoch}:{slot}:{id}");

    /// <summary>Whether an instance is still there, by the key it was published under in an earlier scope.</summary>
    internal bool Has(string publicKey, string bootId, long scopeEpoch)
    {
        lock (_gate) return Scope(_sources).Any(i => PublicKey(bootId, scopeEpoch, i.Slot, i.Id) == publicKey);
    }

    private static bool SameView(AgCacheSource[] left, AgCacheSource[] right) =>
        left.Length == right.Length && left.Zip(right).All(pair =>
            pair.First.Slot == pair.Second.Slot && pair.First.Error == pair.Second.Error
            && pair.First.Instances.Count == pair.Second.Instances.Count
            && pair.First.Instances.Zip(pair.Second.Instances).All(rows =>
                rows.First.Id == rows.Second.Id && rows.First.CheckedAt == rows.Second.CheckedAt
                && rows.First.Windows.SequenceEqual(rows.Second.Windows)
                && rows.First.Reasons.SequenceEqual(rows.Second.Reasons)));

    private bool Append(AgCacheSource source)
    {
        Directory.CreateDirectory(directory);
        using var db = Open(source.Slot, SqliteOpenMode.ReadWriteCreate);
        if (!_initialized.Contains(source.Slot))
        {
            using (var wal = Sql(db, null, "PRAGMA journal_mode = WAL;"))
                wal.ExecuteScalar();
            using var init = db.BeginTransaction();
            using var ddl = Sql(db, init, Schema);
            ddl.ExecuteNonQuery();
            init.Commit();
            _initialized.Add(source.Slot);
        }

        using var tx = db.BeginTransaction();
        var changed = false;
        foreach (var instance in source.Instances)
        {
            if (instance.CheckedAt is not { } at) continue;
            foreach (var window in instance.Windows)
            {
                var (label, group, seconds) = window.Pool;
                var mapping = window.Pool.Mapping;
                using var binding = Sql(db, tx, """
                    SELECT binding_id FROM ag_pool_binding
                    WHERE source_slot = $slot AND instance_id = $instance AND pool_name = $label
                      AND ifnull(group_name, '') = ifnull($group, '')
                      AND ifnull(window_seconds, -1) = ifnull($seconds, -1);
                    """, ("$slot", source.Slot), ("$instance", instance.Id), ("$label", label),
                    ("$group", group), ("$seconds", seconds));
                var bindingId = binding.ExecuteScalar();
                if (bindingId is null)
                {
                    using var insert = Sql(db, tx, """
                        INSERT INTO ag_pool_binding(source_slot,instance_id,pool_name,group_name,window_seconds,status,mapping_source)
                        VALUES($slot,$instance,$label,$group,$seconds,$status,$mapping)
                        RETURNING binding_id;
                        """, ("$slot", source.Slot), ("$instance", instance.Id), ("$label", label),
                        ("$group", group), ("$seconds", seconds), ("$status", window.Status), ("$mapping", mapping));
                    bindingId = insert.ExecuteScalar();
                }

                using var observation = Sql(db, tx, """
                    INSERT INTO ag_quota_observation(binding_id,checked_at,window_seconds,status,mapping_source,used_percent,reset_at)
                    SELECT binding_id,$at,window_seconds,$status,mapping_source,$used,$reset
                    FROM ag_pool_binding WHERE binding_id = $binding
                    ON CONFLICT DO NOTHING RETURNING observation_id;
                    """, ("$binding", bindingId), ("$at", at.UtcTicks), ("$status", window.Status),
                    ("$used", window.Used), ("$reset", window.Reset?.UtcTicks));
                if (observation.ExecuteScalar() is null) continue;

                changed = true;
                AppendAdjacent(db, tx, (long)bindingId!, at.UtcTicks);
            }
        }
        tx.Commit();
        return changed;
    }

    private static void AppendAdjacent(SqliteConnection db, SqliteTransaction tx, long bindingId, long at)
    {
        using var nearby = Sql(db, tx, """
            SELECT o.observation_id,o.checked_at,o.used_percent,o.reset_at,
                   o.window_seconds IS b.window_seconds AND o.mapping_source=b.mapping_source
            FROM ag_quota_observation o JOIN ag_pool_binding b ON b.binding_id=o.binding_id
            WHERE o.binding_id=$id AND o.checked_at IN (
                $at,
                (SELECT MAX(checked_at) FROM ag_quota_observation WHERE binding_id=$id AND checked_at<$at),
                (SELECT MIN(checked_at) FROM ag_quota_observation WHERE binding_id=$id AND checked_at>$at))
            ORDER BY o.checked_at;
            """, ("$id", bindingId), ("$at", at));
        var rows = new List<Row>(3);
        using (var reader = nearby.ExecuteReader())
        {
            while (reader.Read())
            {
                if (!reader.GetBoolean(4)) throw new InvalidDataException("observation_binding_mismatch");
                rows.Add(ReadRow(reader, 0));
            }
        }

        var points = Collapse(rows).ToArray();
        var index = Array.FindIndex(points, row => row.At == at);
        var center = points[index];
        if (center.Conflict) return;
        if (index > 0 && !points[index - 1].Conflict)
            AppendEdge(db, tx, bindingId, points[index - 1], center);
        if (index + 1 < points.Length && !points[index + 1].Conflict)
            AppendEdge(db, tx, bindingId, center, points[index + 1]);
    }

    private static void AppendEdge(SqliteConnection db, SqliteTransaction tx, long bindingId, Row left, Row right)
    {
        using var edge = Sql(db, tx, """
            INSERT INTO ag_quota_transition(left_id,right_id,window_seconds,status,mapping_source,kind)
            SELECT l.observation_id,r.observation_id,r.window_seconds,r.status,r.mapping_source,$kind
            FROM ag_quota_observation l JOIN ag_quota_observation r ON l.binding_id=r.binding_id
            WHERE l.observation_id=$left AND r.observation_id=$right AND r.binding_id=$binding
            ON CONFLICT DO NOTHING;
            """, ("$left", left.Id), ("$right", right.Id), ("$binding", bindingId),
            ("$kind", Classify(left, right)));
        edge.ExecuteNonQuery();
    }

    internal ReadSnapshot OpenSnapshot(ISnapshotRevisionTracker revisions)
    {
        lock (_gate)
        {
            var captured = revisions.Capture();
            var sources = new List<ReadSource>();
            try
            {
                foreach (var source in _sources.Where(s => s.Instances.Count != 0))
                    sources.Add(OpenReadSource(source));
                return new(captured, _viewVersion, _polled,
                    Sorted(_reasons.Concat(_sources.Where(s => s.Error is not null && s.Error != "settings_missing").Select(s => s.Error!))),
                    sources);
            }
            catch
            {
                foreach (var source in sources) source.Dispose();
                throw;
            }
        }
    }

    private ReadSource OpenReadSource(AgCacheSource source)
    {
        if (!File.Exists(DatabasePath(source.Slot))) return new(source, null, null, false);
        SqliteConnection? db = null;
        SqliteTransaction? transaction = null;
        try
        {
            db = Open(source.Slot, SqliteOpenMode.ReadOnly);
            transaction = db.BeginTransaction(deferred: true);
            // Pin the WAL view before releasing the store gate and permitting another commit.
            using var pin = Sql(db, transaction, "SELECT binding_id FROM ag_pool_binding LIMIT 1;");
            pin.ExecuteScalar();
            return new(source, db, transaction, false);
        }
        catch (Exception e) when (IsStorageFailure(e))
        {
            transaction?.Dispose();
            db?.Dispose();
            return new(source, null, null, true);
        }
    }

    internal sealed class ReadSnapshot(SnapshotFence fence, long version, bool polled,
        string[] sourceReasons, List<ReadSource> sources) : IDisposable
    {
        internal SnapshotFence Fence => fence;
        internal long Version => version;
        internal bool Polled => polled;

        internal AgView Project(DateTimeOffset asOf, DateTimeOffset from, DateTimeOffset to,
            string? requestedInstance, CancellationToken token, out bool knownInstance)
        {
            var instances = new List<AgInstance>();
            var reasons = new HashSet<string>(sourceReasons, StringComparer.Ordinal);
            var expiry = new List<DateTimeOffset>();
            knownInstance = requestedInstance is null;
            foreach (var source in sources)
            {
                if (source.Source.Error is { } error) reasons.Add(error);
                if (source.Failed) reasons.Add("read_failed");
                foreach (var instance in source.Source.Instances.OrderBy(i => i.Id, StringComparer.Ordinal))
                {
                    token.ThrowIfCancellationRequested();
                    var instanceReasons = new HashSet<string>(instance.Reasons, StringComparer.Ordinal);
                    var publicKey = PublicKey(fence.BootId, fence.ScopeEpoch, source.Source.Slot, instance.Id);
                    if (requestedInstance is not null && requestedInstance != publicKey) continue;
                    AgPool[] pools;
                    try
                    {
                        pools = ReadPools(source, instance, publicKey, asOf, from, to, expiry);
                    }
                    catch (Exception e) when (IsStorageFailure(e))
                    {
                        pools = [];
                        instanceReasons.Add("read_failed");
                    }
                    if (source.Failed) instanceReasons.Add("read_failed");
                    if (pools.Length == 0 && instanceReasons.Count > 0
                        && instanceReasons.All(r => r == "cache_missing"))
                        continue;
                    knownInstance = true;
                    if (pools.Length == 0) instanceReasons.Add("no_cache");
                    if (pools.Any(p => p.Current is null)) instanceReasons.Add("unavailable");
                    var state = pools.All(p => p.Current is null) ? "unavailable"
                        : instanceReasons.Count == 0 ? "ready" : "partial";
                    instances.Add(new(publicKey, state, Sorted(instanceReasons), pools)
                        { Owner = Digest($"owner:{source.Source.Slot}:{instance.Id}") });
                    reasons.UnionWith(instanceReasons);
                }
            }

            if (instances.Count == 0) reasons.Add("no_cache");
            var coverage = instances.Count == 0 ? reasons.Count == 1 ? "unavailable" : "partial"
                : instances.All(i => i.State == "ready") && reasons.Count == 0 ? "complete" : "partial";
            if (!polled) reasons.Add("no_cache");
            return new(instances.ToArray(), expiry.Count == 0 ? null : expiry.Min(), coverage, Sorted(reasons));
        }

        public void Dispose()
        {
            foreach (var source in sources) source.Dispose();
        }
    }

    internal sealed record ReadSource(AgCacheSource Source, SqliteConnection? Database,
        SqliteTransaction? Transaction, bool Failed) : IDisposable
    {
        public void Dispose()
        {
            Transaction?.Dispose();
            Database?.Dispose();
        }
    }

    private static AgPool[] ReadPools(ReadSource source, AgCacheInstance instance, string publicKey,
        DateTimeOffset asOf, DateTimeOffset from, DateTimeOffset to, List<DateTimeOffset> expiry)
    {
        if (source.Database is not { } db) return [];
        using var query = Sql(db, source.Transaction, """
            SELECT b.binding_id,b.pool_name,b.group_name,b.window_seconds,
                   o.observation_id,o.checked_at,o.used_percent,o.reset_at
            FROM ag_pool_binding b
            JOIN ag_quota_observation o ON o.binding_id=b.binding_id
            WHERE b.source_slot=$slot AND b.instance_id=$id AND (
                (o.checked_at >= $from AND o.checked_at < $to)
                OR o.checked_at = (SELECT MAX(checked_at) FROM ag_quota_observation
                    WHERE binding_id=b.binding_id AND checked_at < $from)
                OR o.checked_at = (SELECT MAX(checked_at) FROM ag_quota_observation
                    WHERE binding_id=b.binding_id AND checked_at <= $asOf))
            ORDER BY b.binding_id,o.checked_at;
            """, ("$slot", source.Source.Slot), ("$id", instance.Id), ("$from", from.UtcTicks),
            ("$to", to.UtcTicks), ("$asOf", asOf.UtcTicks));
        var pools = new Dictionary<long, (AgPoolIdentity Pool, List<Row> Rows)>();
        using (var reader = query.ExecuteReader())
        {
            while (reader.Read())
            {
                var id = reader.GetInt64(0);
                if (!pools.TryGetValue(id, out var pool))
                {
                    var identity = new AgPoolIdentity(reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2),
                        reader.IsDBNull(3) ? null : reader.GetInt32(3));
                    pool = (identity, []);
                    pools.Add(id, pool);
                }
                pool.Rows.Add(ReadRow(reader, 4));
            }
        }

        var available = instance.Windows.Select(w => w.Pool).ToHashSet();
        var gemini = instance.Windows.Where(w => w.GeminiById).Select(w => w.Pool).ToHashSet();
        return pools.Select(kv =>
        {
            var (identity, rows) = kv.Value;
            var points = Collapse(rows).ToArray();
            var latest = points[^1];
            var poolReasons = new List<string> { "no_proven_binding", "no_scale" };
            AgPoint? current = null;
            var state = latest.Conflict ? "conflict"
                : !available.Contains(identity) || !latest.Used.HasValue ? "unavailable"
                : asOf.UtcTicks - latest.At > Freshness.Ticks ? "stale"
                : latest.Reset <= asOf.UtcTicks ? "expired" : null;
            if (state is null)
            {
                current = Point(latest);
                expiry.Add(Expires(current));
            }
            else poolReasons.Add(state);

            // The query retains the true predecessor of the lower bound. It may also
            // include the latest point after 'to' for current, but that point has no visible edge.
            var history = points.Where(p => p.At >= from.UtcTicks && p.At < to.UtcTicks).Select(Point).ToArray();
            var edges = points.Zip(points.Skip(1))
                .Where(pair => pair.Second.At >= from.UtcTicks && pair.Second.At < to.UtcTicks)
                .Select(pair =>
                {
                    var kind = Classify(pair.First, pair.Second);
                    return new AgEdge(Instant(pair.First.At), Instant(pair.Second.At), kind,
                        kind is "rise" or "flat" or "fall_unverified" ? pair.Second.Used - pair.First.Used : null);
                }).ToArray();

            var poolKey = Digest(string.Create(CultureInfo.InvariantCulture,
                $"pool:{publicKey}:{identity.Label.Length}:{identity.Label}:{identity.Group?.Length ?? -1}:{identity.Group}:{identity.Seconds}"));
            var verified = gemini.Contains(identity) && instance.CheckedAt?.UtcTicks == latest.At;
            return new AgPool(poolKey, identity.Label, verified ? "Gemini Models" : identity.Group, identity.Seconds,
                verified ? "t3_cache_window_id" : identity.Mapping, current, history, edges, Sorted(poolReasons))
                { Last = (points.LastOrDefault(p => p.Used.HasValue && p.At <= asOf.UtcTicks) ?? LastWithNumber(kv.Key)) is { } known ? Point(known) : null };
        }).ToArray();

        // Only for a pool without any number in what is shown. Two rows of one moment are a conflict and no reading.
        Row? LastWithNumber(long binding)
        {
            using var query = Sql(db, source.Transaction, """
                SELECT observation_id,checked_at,used_percent,reset_at FROM ag_quota_observation
                WHERE binding_id=$id AND checked_at <= $asOf AND used_percent IS NOT NULL
                GROUP BY checked_at HAVING COUNT(*)=1 ORDER BY checked_at DESC LIMIT 1;
                """, ("$id", binding), ("$asOf", asOf.UtcTicks));
            using var reader = query.ExecuteReader();
            return reader.Read() ? ReadRow(reader, 0) : null;
        }
    }

    private sealed record Row(long Id, long At, double? Used, long? Reset, bool Conflict = false);
    private static Row ReadRow(SqliteDataReader reader, int i) => new(reader.GetInt64(i), reader.GetInt64(i + 1),
        reader.IsDBNull(i + 2) ? null : reader.GetDouble(i + 2),
        reader.IsDBNull(i + 3) ? null : reader.GetInt64(i + 3));

    private static IEnumerable<Row> Collapse(IEnumerable<Row> rows) =>
        rows.GroupBy(r => r.At).Select(group => group.Count() == 1 ? group.Single() : new Row(0, group.Key, null, null, true));

    private static DateTimeOffset Instant(long ticks) => new(ticks, TimeSpan.Zero);

    internal static DateTimeOffset Expires(AgPoint point)
    {
        var freshUntil = point.CheckedAt + Freshness;
        return point.ResetAt is { } reset && reset < freshUntil ? reset : freshUntil;
    }

    private static AgPoint Point(Row row) => new(Instant(row.At), row.Reset is { } reset ? Instant(reset) : null,
        row.Used, 100 - row.Used,
        row.Conflict ? "conflict" : !row.Used.HasValue ? "missing" : row.Reset is null ? "no_reset" : "observed");

    private static string Classify(Row left, Row right)
    {
        if (left.Conflict || right.Conflict || left.Used is null || right.Used is null
            || left.Reset is not { } a || right.Reset is not { } b || right.At - left.At > Freshness.Ticks)
            return "gap";
        if (Math.Abs(b - a) > ResetJitter.Ticks) return "reset_changed";
        if (right.At >= Math.Min(a, b)) return "gap";
        return right.Used > left.Used ? "rise" : right.Used < left.Used ? "fall_unverified" : "flat";
    }

    private static string[] Sorted(IEnumerable<string> reasons) => reasons.Distinct().Order(StringComparer.Ordinal).ToArray();

    internal static bool IsStorageFailure(Exception e) =>
        e is SqliteException or IOException or UnauthorizedAccessException or InvalidDataException;

    internal SqliteConnection Open(string slot, SqliteOpenMode mode)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath(slot),
            Mode = mode,
            Pooling = false,
            DefaultTimeout = 2
        }.ConnectionString);
        try
        {
            db.Open();
            SqliteSession.Configure(db);
            using (var set = Sql(db, null, "PRAGMA foreign_keys = ON; PRAGMA recursive_triggers = ON;"))
                set.ExecuteNonQuery();
            foreach (var pragma in new[] { "PRAGMA foreign_keys;", "PRAGMA recursive_triggers;" })
            {
                using var check = Sql(db, null, pragma);
                if (check.ExecuteScalar() is not 1L) throw new InvalidDataException("observation_sqlite_pragma");
            }
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    private static SqliteCommand Sql(SqliteConnection db, SqliteTransaction? tx, string sql,
        params (string Name, object? Value)[] parameters)
    {
        var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private const string Schema = """
        PRAGMA foreign_keys = ON;
        PRAGMA recursive_triggers = ON;
        CREATE TABLE IF NOT EXISTS ag_pool_binding(
          binding_id INTEGER PRIMARY KEY,
          source_slot TEXT NOT NULL CHECK(length(source_slot)=64 AND source_slot NOT GLOB '*[^0-9a-f]*'),
          instance_id TEXT NOT NULL CHECK(length(instance_id) BETWEEN 1 AND 128),
          pool_name TEXT NOT NULL CHECK(length(trim(pool_name))>0),
          group_name TEXT CHECK(group_name IS NULL OR length(trim(group_name))>0),
          window_seconds INTEGER CHECK(window_seconds IN (18000,604800)),
          status TEXT NOT NULL CHECK(status IN ('observed','missing')),
          mapping_source TEXT NOT NULL CHECK(mapping_source IN ('t3_cache_group_label','t3_cache_label')),
          CHECK((group_name IS NOT NULL)=(mapping_source='t3_cache_group_label'))
        );
        CREATE UNIQUE INDEX IF NOT EXISTS ag_binding_uq
        ON ag_pool_binding(source_slot,instance_id,pool_name,ifnull(group_name,''),ifnull(window_seconds,-1));
        CREATE TABLE IF NOT EXISTS ag_quota_observation(
          observation_id INTEGER PRIMARY KEY,
          binding_id INTEGER NOT NULL REFERENCES ag_pool_binding(binding_id),
          checked_at INTEGER NOT NULL CHECK(checked_at>=0),
          window_seconds INTEGER CHECK(window_seconds IN (18000,604800)),
          status TEXT NOT NULL CHECK(status IN ('observed','missing')),
          mapping_source TEXT NOT NULL CHECK(mapping_source IN ('t3_cache_group_label','t3_cache_label')),
          used_percent REAL CHECK(used_percent BETWEEN 0 AND 100),
          reset_at INTEGER CHECK(reset_at IS NULL OR reset_at>=0),
          CHECK((status='observed')=(used_percent IS NOT NULL))
        );
        CREATE UNIQUE INDEX IF NOT EXISTS ag_observation_uq
        ON ag_quota_observation(binding_id,checked_at,status,ifnull(used_percent,-1),ifnull(reset_at,-1));
        CREATE TABLE IF NOT EXISTS ag_quota_transition(
          left_id INTEGER NOT NULL REFERENCES ag_quota_observation(observation_id),
          right_id INTEGER NOT NULL REFERENCES ag_quota_observation(observation_id),
          window_seconds INTEGER CHECK(window_seconds IN (18000,604800)),
          status TEXT NOT NULL CHECK(status IN ('observed','missing')),
          mapping_source TEXT NOT NULL CHECK(mapping_source IN ('t3_cache_group_label','t3_cache_label')),
          kind TEXT NOT NULL CHECK(kind IN ('rise','flat','fall_unverified','reset_changed','gap')),
          PRIMARY KEY(left_id,right_id),
          CHECK(left_id<>right_id)
        );
        CREATE TRIGGER IF NOT EXISTS ag_pool_binding_bu BEFORE UPDATE ON ag_pool_binding
        BEGIN SELECT RAISE(ABORT,'ag_pool_binding_bu append-only'); END;
        CREATE TRIGGER IF NOT EXISTS ag_pool_binding_bd BEFORE DELETE ON ag_pool_binding
        BEGIN SELECT RAISE(ABORT,'ag_pool_binding_bd append-only'); END;
        CREATE TRIGGER IF NOT EXISTS ag_quota_observation_bu BEFORE UPDATE ON ag_quota_observation
        BEGIN SELECT RAISE(ABORT,'ag_quota_observation_bu append-only'); END;
        CREATE TRIGGER IF NOT EXISTS ag_quota_observation_bd BEFORE DELETE ON ag_quota_observation
        BEGIN SELECT RAISE(ABORT,'ag_quota_observation_bd append-only'); END;
        CREATE TRIGGER IF NOT EXISTS ag_quota_transition_bu BEFORE UPDATE ON ag_quota_transition
        BEGIN SELECT RAISE(ABORT,'ag_quota_transition_bu append-only'); END;
        CREATE TRIGGER IF NOT EXISTS ag_quota_transition_bd BEFORE DELETE ON ag_quota_transition
        BEGIN SELECT RAISE(ABORT,'ag_quota_transition_bd append-only'); END;
        """;
}

