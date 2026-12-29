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

    /// <summary>False when the instance is revoked or awaiting a valid reading under a new identity.</summary>
    internal bool CardEligible { get; init; } = true;

    /// <summary>True when an ungrouped binding contains both Gemini-proven and non-Gemini/conflict observations.</summary>
    internal bool HasMixedEvidence { get; init; }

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
    private readonly HashSet<(string Slot, string Id)> _revoked = [];
    private readonly Dictionary<(string Slot, string Id), long> _heldSince = [];
    private AgCacheSource[] _sources = [];
    private string[] _reasons = [];
    private bool _polled;
    private long _viewVersion;

    private static bool IsRevokingReason(string reason) => reason is
        "disabled" or "not_ready" or "instance_mismatch" or "needs_usage_access" or "unsupported";

    private static bool IsRevokedInstance(AgCacheInstance instance) =>
        instance.Reasons.Any(IsRevokingReason);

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
            var previousHeld = HeldScope(_sources, _revoked).ToArray();
            var previousRevoked = _revoked.OrderBy(x => x.Slot, StringComparer.Ordinal)
                .ThenBy(x => x.Id, StringComparer.Ordinal).ToArray();
            var changed = false;
            var next = new List<AgCacheSource>();
            var activeSlots = new HashSet<string>(StringComparer.Ordinal);
            foreach (var source in poll.Sources.OrderBy(s => s.Slot, StringComparer.Ordinal))
            {
                activeSlots.Add(source.Slot);
                if (source.Error is { } error)
                {
                    var previous = _sources.FirstOrDefault(s => s.Slot == source.Slot);
                    if (error == "settings_missing")
                    {
                        if (File.Exists(DatabasePath(source.Slot)))
                        {
                            try { RecordAllSlotInstancesRevoked(source.Slot, "removed"); }
                            catch (Exception e) when (IsStorageFailure(e)) { }
                        }
                        _revoked.RemoveWhere(pair => pair.Slot == source.Slot);
                        next.Add(source with { Instances = [] });
                    }
                    else
                    {
                        next.Add(source with
                        {
                            Instances = previous is null
                                ? [] : previous.Instances.Select(row => row with { Windows = [], Reasons = [error] }).ToArray()
                        });
                    }
                    continue;
                }

                try
                {
                    var hasWindows = source.Instances.Any(i => i.Windows.Count != 0);
                    var dbExists = File.Exists(DatabasePath(source.Slot));
                    if (hasWindows || dbExists)
                    {
                        changed |= AppendAndSyncLifecycle(source, hasWindows);
                    }
                    else
                    {
                        _revoked.RemoveWhere(pair => pair.Slot == source.Slot);
                        foreach (var inst in source.Instances.Where(IsRevokedInstance))
                            _revoked.Add((source.Slot, inst.Id));
                    }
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

            _revoked.RemoveWhere(pair => !activeSlots.Contains(pair.Slot));
            var incoming = next.ToArray();
            var currentHeld = HeldScope(incoming, _revoked).ToArray();
            var scopeChanged = _polled && !previousHeld.SequenceEqual(currentHeld);
            var revokedChanged = !previousRevoked.SequenceEqual(_revoked
                .OrderBy(x => x.Slot, StringComparer.Ordinal)
                .ThenBy(x => x.Id, StringComparer.Ordinal));
            if (changed || scopeChanged)
                tracker?.Advance(changed ? SnapshotSource.Ag : SnapshotSource.None, scopeChanged, SnapshotSource.Ag);

            var currentEpoch = tracker?.Capture().ScopeEpoch ?? 0L;
            var currentHeldSet = currentHeld.ToHashSet();
            foreach (var staleKey in _heldSince.Keys.Where(k => !currentHeldSet.Contains(k)).ToArray())
                _heldSince.Remove(staleKey);
            foreach (var heldKey in currentHeld)
                _heldSince.TryAdd(heldKey, currentEpoch);

            if (changed || !_polled || revokedChanged || !_reasons.SequenceEqual(poll.Reasons) || !SameView(_sources, incoming))
                _viewVersion++;
            _sources = incoming;
            _reasons = [.. poll.Reasons];
            _polled = true;
        }
    }

    private static IEnumerable<(string Slot, string Id)> HeldScope(
        IEnumerable<AgCacheSource> sources, HashSet<(string Slot, string Id)> revoked) =>
        sources.SelectMany(s => s.Instances
            .Where(i => !IsRevokedInstance(i) && !revoked.Contains((s.Slot, i.Id)))
            .OrderBy(i => i.Id, StringComparer.Ordinal)
            .Select(i => (s.Slot, i.Id)));

    private static string PublicKey(string bootId, long scopeEpoch, string slot, string id) =>
        Digest($"instance:{bootId}:{scopeEpoch}:{slot}:{id}");

    /// <summary>Whether an instance is still continuously held since the scope in which <paramref name="publicKey"/> was published.</summary>
    internal bool Has(string publicKey, string bootId, long scopeEpoch)
    {
        lock (_gate)
        {
            if (tracker is not null && !string.Equals(tracker.Capture().BootId, bootId, StringComparison.Ordinal))
                return false;
            return HeldScope(_sources, _revoked).Any(i =>
                _heldSince.TryGetValue(i, out var heldSince)
                && scopeEpoch >= heldSince
                && PublicKey(bootId, scopeEpoch, i.Slot, i.Id) == publicKey);
        }
    }

    private static bool SameView(AgCacheSource[] left, AgCacheSource[] right) =>
        left.Length == right.Length && left.Zip(right).All(pair =>
            pair.First.Slot == pair.Second.Slot && pair.First.Error == pair.Second.Error
            && pair.First.Instances.Count == pair.Second.Instances.Count
            && pair.First.Instances.Zip(pair.Second.Instances).All(rows =>
                rows.First.Id == rows.Second.Id && rows.First.CheckedAt == rows.Second.CheckedAt
                && rows.First.Windows.SequenceEqual(rows.Second.Windows)
                && rows.First.Reasons.SequenceEqual(rows.Second.Reasons)));

    private void EnsureSchema(SqliteConnection db, string slot)
    {
        if (_initialized.Contains(slot)) return;
        using (var wal = Sql(db, null, "PRAGMA journal_mode = WAL;"))
            wal.ExecuteScalar();

        var needsLegacyMigration = false;
        using (var check = Sql(db, null, """
            SELECT sql FROM sqlite_schema
            WHERE type='table' AND name IN ('ag_pool_binding','ag_quota_observation','ag_quota_transition');
            """))
        using (var reader = check.ExecuteReader())
        {
            while (reader.Read())
            {
                if (!reader.IsDBNull(0) && reader.GetString(0).Contains("IN (18000,604800)", StringComparison.Ordinal))
                    needsLegacyMigration = true;
            }
        }

        if (needsLegacyMigration)
        {
            // PRAGMA foreign_keys only takes effect outside a transaction in SQLite.
            using (var fkOff = Sql(db, null, "PRAGMA foreign_keys = OFF;"))
                fkOff.ExecuteNonQuery();
            try
            {
                using var tx = db.BeginTransaction();
                using (var migrate = Sql(db, tx, MigrateLegacyWindowConstraintsSql))
                    migrate.ExecuteNonQuery();
                using (var ddl = Sql(db, tx, Schema))
                    ddl.ExecuteNonQuery();
                using (var fkCheck = Sql(db, tx, "PRAGMA foreign_key_check;"))
                using (var fkReader = fkCheck.ExecuteReader())
                {
                    if (fkReader.Read()) throw new InvalidDataException("observation_migration_fk");
                }
                tx.Commit();
            }
            finally
            {
                using var fkOn = Sql(db, null, "PRAGMA foreign_keys = ON;");
                fkOn.ExecuteNonQuery();
                using var verifyFk = Sql(db, null, "PRAGMA foreign_keys;");
                if (verifyFk.ExecuteScalar() is not 1L) throw new InvalidDataException("observation_sqlite_pragma");
            }
        }
        else
        {
            using var init = db.BeginTransaction();
            using var ddl = Sql(db, init, Schema);
            ddl.ExecuteNonQuery();
            init.Commit();
        }
        _initialized.Add(slot);
    }

    private void RecordAllSlotInstancesRevoked(string slot, string reason)
    {
        using var db = Open(slot, SqliteOpenMode.ReadWrite);
        EnsureSchema(db, slot);
        using var tx = db.BeginTransaction();
        var latest = ReadLatestIdentityEvents(db, tx, slot);
        var dbInstances = ReadDistinctBindingInstances(db, tx, slot);
        foreach (var id in dbInstances)
            RecordRevocationIfNeeded(db, tx, slot, id, reason, latest);
        tx.Commit();
    }

    private bool AppendAndSyncLifecycle(AgCacheSource source, bool createIfMissing)
    {
        if (createIfMissing) Directory.CreateDirectory(directory);
        using var db = Open(source.Slot, createIfMissing ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadWrite);
        EnsureSchema(db, source.Slot);

        using var tx = db.BeginTransaction();
        var changed = false;
        var latestEvents = ReadLatestIdentityEvents(db, tx, source.Slot);
        var presentIds = new HashSet<string>(source.Instances.Select(i => i.Id), StringComparer.Ordinal);

        // 1. Revoke any instance that was removed from settings.json.
        foreach (var dbId in ReadDistinctBindingInstances(db, tx, source.Slot))
        {
            if (!presentIds.Contains(dbId))
                RecordRevocationIfNeeded(db, tx, source.Slot, dbId, "removed", latestEvents);
        }

        // 2. Revoke any configured instance currently in a terminal identity state (signedOut/not_ready, disabled, mismatch).
        foreach (var instance in source.Instances)
        {
            var revokingReason = instance.Reasons.FirstOrDefault(IsRevokingReason);
            if (revokingReason is not null)
                RecordRevocationIfNeeded(db, tx, source.Slot, instance.Id, revokingReason, latestEvents);
        }

        // 3. Append new observations and per-observation group evidence for healthy instances.
        foreach (var instance in source.Instances)
        {
            if (IsRevokedInstance(instance) || instance.CheckedAt is not { } at || instance.Windows.Count == 0)
                continue;
            var hasEvent = latestEvents.TryGetValue(instance.Id, out var prevEvent);
            var isRevokedInDb = hasEvent && prevEvent.Kind == "revoked";
            var revokedFloorObsId = hasEvent ? prevEvent.MaxObsId : 0L;
            var insertedNumeric = false;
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
                var insertedObj = observation.ExecuteScalar();
                if (insertedObj is null)
                {
                    // Duplicate observation (ON CONFLICT DO NOTHING): only record additional group evidence
                    // (e.g. same-timestamp Gemini vs non-Gemini conflict) when the matched observation belongs
                    // to the current active post-revocation identity, never for a revoked or pre-revocation row.
                    if (group is null && !isRevokedInDb)
                    {
                        using var findObs = Sql(db, tx, """
                            SELECT observation_id FROM ag_quota_observation
                            WHERE binding_id = $binding AND checked_at = $at AND status = $status
                              AND ifnull(used_percent, -1) = ifnull($used, -1)
                              AND ifnull(reset_at, -1) = ifnull($reset, -1)
                            LIMIT 1;
                            """, ("$binding", bindingId), ("$at", at.UtcTicks), ("$status", window.Status),
                            ("$used", window.Used), ("$reset", window.Reset?.UtcTicks));
                        var existingObj = findObs.ExecuteScalar();
                        if (existingObj is not null)
                        {
                            var existingObsId = Convert.ToInt64(existingObj, CultureInfo.InvariantCulture);
                            if (existingObsId > revokedFloorObsId)
                                changed |= AppendGroupEvidence(db, tx, (long)bindingId!, existingObsId, at.UtcTicks, window.GeminiById);
                        }
                    }
                    continue;
                }

                var insertedObsId = Convert.ToInt64(insertedObj, CultureInfo.InvariantCulture);
                if (group is null)
                    AppendGroupEvidence(db, tx, (long)bindingId!, insertedObsId, at.UtcTicks, window.GeminiById);

                if (window.Used.HasValue && (!isRevokedInDb || insertedObsId > revokedFloorObsId))
                    insertedNumeric = true;

                changed = true;
                AppendAdjacent(db, tx, (long)bindingId!, at.UtcTicks, revokedFloorObsId);
            }

            // A previously revoked instance only regains active holding once a genuinely new
            // numeric observation row (observation_id > revokedMaxObservationId) is actually inserted.
            if (insertedNumeric && isRevokedInDb)
            {
                using var verify = Sql(db, tx, """
                    INSERT INTO instance_identity_event(source_slot, instance_id, kind, max_observation_id, checked_at, reason)
                    VALUES($slot, $id, 'verified', $maxObs, $at, 'observed');
                    """, ("$slot", source.Slot), ("$id", instance.Id),
                    ("$maxObs", prevEvent.MaxObsId), ("$at", at.UtcTicks));
                verify.ExecuteNonQuery();
                latestEvents[instance.Id] = ("verified", prevEvent.MaxObsId);
            }
        }
        tx.Commit();

        _revoked.RemoveWhere(pair => pair.Slot == source.Slot);
        foreach (var instance in source.Instances)
        {
            if (IsRevokedInstance(instance)
                || (latestEvents.TryGetValue(instance.Id, out var ev) && ev.Kind == "revoked"))
                _revoked.Add((source.Slot, instance.Id));
        }

        return changed;
    }

    private static bool AppendGroupEvidence(SqliteConnection db, SqliteTransaction tx,
        long bindingId, long observationId, long atTicks, bool isGemini)
    {
        var inserted = false;
        var flag = isGemini ? 1 : 0;
        using (var obsEv = Sql(db, tx, """
            INSERT INTO observation_group_evidence(observation_id, is_gemini)
            VALUES($obs, $gemini)
            ON CONFLICT DO NOTHING RETURNING 1;
            """, ("$obs", observationId), ("$gemini", flag)))
        {
            if (obsEv.ExecuteScalar() is not null) inserted = true;
        }
        using (var poolEv = Sql(db, tx, """
            INSERT INTO pool_group_evidence(binding_id, checked_at, is_gemini)
            VALUES($binding, $at, $gemini)
            ON CONFLICT DO NOTHING RETURNING 1;
            """, ("$binding", bindingId), ("$at", atTicks), ("$gemini", flag)))
        {
            if (poolEv.ExecuteScalar() is not null) inserted = true;
        }
        return inserted;
    }

    private static Dictionary<string, (string Kind, long MaxObsId)> ReadLatestIdentityEvents(
        SqliteConnection db, SqliteTransaction? tx, string slot)
    {
        var result = new Dictionary<string, (string Kind, long MaxObsId)>(StringComparer.Ordinal);
        if (!HasTable(db, tx, "instance_identity_event")) return result;
        using var cmd = Sql(db, tx, """
            SELECT e.instance_id, e.kind, e.max_observation_id
            FROM instance_identity_event e
            WHERE e.source_slot = $slot
              AND e.event_id = (
                  SELECT MAX(e2.event_id) FROM instance_identity_event e2
                  WHERE e2.source_slot = e.source_slot AND e2.instance_id = e.instance_id
              );
            """, ("$slot", slot));
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            result[reader.GetString(0)] = (reader.GetString(1), reader.GetInt64(2));
        return result;
    }

    private static List<string> ReadDistinctBindingInstances(SqliteConnection db, SqliteTransaction tx, string slot)
    {
        var ids = new List<string>();
        using var cmd = Sql(db, tx, "SELECT DISTINCT instance_id FROM ag_pool_binding WHERE source_slot = $slot;",
            ("$slot", slot));
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) ids.Add(reader.GetString(0));
        return ids;
    }

    private static void RecordRevocationIfNeeded(
        SqliteConnection db,
        SqliteTransaction tx,
        string slot,
        string instanceId,
        string reason,
        Dictionary<string, (string Kind, long MaxObsId)> latestEvents)
    {
        using var maxCmd = Sql(db, tx, """
            SELECT COALESCE(MAX(o.observation_id), 0)
            FROM ag_quota_observation o
            JOIN ag_pool_binding b ON b.binding_id = o.binding_id
            WHERE b.source_slot = $slot AND b.instance_id = $id;
            """, ("$slot", slot), ("$id", instanceId));
        var maxObsId = Convert.ToInt64(maxCmd.ExecuteScalar() ?? 0L, CultureInfo.InvariantCulture);
        if (maxObsId <= 0) return;

        if (latestEvents.TryGetValue(instanceId, out var prior)
            && prior.Kind == "revoked" && prior.MaxObsId >= maxObsId)
            return;

        using var ins = Sql(db, tx, """
            INSERT INTO instance_identity_event(source_slot, instance_id, kind, max_observation_id, checked_at, reason)
            VALUES($slot, $id, 'revoked', $maxObs, NULL, $reason);
            """, ("$slot", slot), ("$id", instanceId), ("$maxObs", maxObsId), ("$reason", reason));
        ins.ExecuteNonQuery();
        latestEvents[instanceId] = ("revoked", maxObsId);
    }

    private static void AppendAdjacent(SqliteConnection db, SqliteTransaction tx, long bindingId, long at, long minObsId)
    {
        using var nearby = Sql(db, tx, """
            SELECT o.observation_id,o.checked_at,o.used_percent,o.reset_at,
                   o.window_seconds IS b.window_seconds AND o.mapping_source=b.mapping_source
            FROM ag_quota_observation o JOIN ag_pool_binding b ON b.binding_id=o.binding_id
            WHERE o.binding_id=$id AND o.observation_id>$minObsId AND o.checked_at IN (
                $at,
                (SELECT MAX(checked_at) FROM ag_quota_observation WHERE binding_id=$id AND observation_id>$minObsId AND checked_at<$at),
                (SELECT MIN(checked_at) FROM ag_quota_observation WHERE binding_id=$id AND observation_id>$minObsId AND checked_at>$at))
            ORDER BY o.checked_at;
            """, ("$id", bindingId), ("$at", at), ("$minObsId", minObsId));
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
        if (index < 0) return;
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
                    long identityGeneration = 0;
                    try
                    {
                        pools = ReadPools(source, instance, publicKey, asOf, from, to, expiry, out identityGeneration);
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
                    var ownerSeed = identityGeneration > 0
                        ? string.Create(CultureInfo.InvariantCulture, $"owner:{source.Source.Slot}:{instance.Id}:v{identityGeneration}")
                        : $"owner:{source.Source.Slot}:{instance.Id}";
                    instances.Add(new(publicKey, state, Sorted(instanceReasons), pools)
                        { Owner = Digest(ownerSeed) });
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
        DateTimeOffset asOf, DateTimeOffset from, DateTimeOffset to, List<DateTimeOffset> expiry,
        out long identityGeneration)
    {
        identityGeneration = 0;
        if (source.Database is not { } db) return [];

        // Unified Google cutoff: readings already admitted within ClockSkewTolerance remain visible
        // at asOf across cards, QuickLook, and subsequent cache failures; display timestamps in
        // (asOf, effectiveAsOf] are normalized to asOf while SQLite retains exact source ticks.
        var effectiveAsOf = asOf + T3CodeAnalyticsService.ClockSkewTolerance;
        var includeSkewedInHistory = to == asOf;
        var historyUpperTicks = includeSkewedInHistory ? effectiveAsOf.UtcTicks : to.UtcTicks;

        DateTimeOffset DisplayInstant(long ticks) => ticks > asOf.UtcTicks ? asOf : Instant(ticks);
        AgPoint DisplayPoint(Row row) => new(
            DisplayInstant(row.At),
            row.Reset is { } reset ? Instant(reset) : null,
            row.Used,
            100 - row.Used,
            row.Conflict ? "conflict" : !row.Used.HasValue ? "missing" : row.Reset is null ? "no_reset" : "observed");

        // Determine instance identity lifecycle state (revoked vs verified vs never revoked).
        // Post-revocation identity boundary is strictly observation_id > revokedThroughObsId (no timestamp exemption).
        var instanceRevoked = IsRevokedInstance(instance);
        long revokedThroughObsId = 0;
        if (HasTable(db, source.Transaction, "instance_identity_event"))
        {
            using var evCmd = Sql(db, source.Transaction, """
                SELECT kind, max_observation_id
                FROM instance_identity_event
                WHERE source_slot = $slot AND instance_id = $id
                ORDER BY event_id DESC LIMIT 1;
                """, ("$slot", source.Source.Slot), ("$id", instance.Id));
            using var evReader = evCmd.ExecuteReader();
            if (evReader.Read())
            {
                var kind = evReader.GetString(0);
                revokedThroughObsId = evReader.GetInt64(1);
                if (kind == "revoked")
                    instanceRevoked = true;
            }
        }

        identityGeneration = revokedThroughObsId;
        var filterPostRevocationOnly = !instanceRevoked && revokedThroughObsId > 0;
        bool IsPostRevocation(Row row) =>
            !instanceRevoked && (revokedThroughObsId == 0 || row.Id > revokedThroughObsId);

        var obsScopeClause = filterPostRevocationOnly ? " AND o.observation_id > $minObsId" : "";
        var subObsScopeClause = filterPostRevocationOnly ? " AND observation_id > $minObsId" : "";
        var historyCompare = includeSkewedInHistory ? "<=" : "<";
        var querySql = $"""
            SELECT b.binding_id,b.pool_name,b.group_name,b.window_seconds,
                   o.observation_id,o.checked_at,o.used_percent,o.reset_at
            FROM ag_pool_binding b
            JOIN ag_quota_observation o ON o.binding_id=b.binding_id
            WHERE b.source_slot=$slot AND b.instance_id=$id{obsScopeClause} AND (
                (o.checked_at >= $from AND o.checked_at {historyCompare} $historyUpper)
                OR o.checked_at = (SELECT MAX(checked_at) FROM ag_quota_observation
                    WHERE binding_id=b.binding_id{subObsScopeClause} AND checked_at < $from)
                OR o.checked_at = (SELECT MAX(checked_at) FROM ag_quota_observation
                    WHERE binding_id=b.binding_id{subObsScopeClause} AND checked_at <= $asOf))
            ORDER BY b.binding_id,o.checked_at;
            """;
        var queryParams = filterPostRevocationOnly
            ? new (string Name, object? Value)[]
            {
                ("$slot", source.Source.Slot), ("$id", instance.Id), ("$from", from.UtcTicks),
                ("$historyUpper", historyUpperTicks), ("$asOf", effectiveAsOf.UtcTicks), ("$minObsId", revokedThroughObsId)
            }
            : new (string Name, object? Value)[]
            {
                ("$slot", source.Source.Slot), ("$id", instance.Id), ("$from", from.UtcTicks),
                ("$historyUpper", historyUpperTicks), ("$asOf", effectiveAsOf.UtcTicks)
            };
        using var query = Sql(db, source.Transaction, querySql, queryParams);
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

        // Per-point (binding_id, checked_at) Gemini evidence with same-timestamp conflict veto,
        // scoped strictly to observation_id > revokedThroughObsId when verified post-revocation.
        var pointEvidence = new Dictionary<(long BindingId, long At), bool>();
        var bindingHasGemini = new HashSet<long>();
        var bindingHasOther = new HashSet<long>();
        var hasEvidenceTable = HasTable(db, source.Transaction, "pool_group_evidence");
        var hasObsEvidenceTable = HasTable(db, source.Transaction, "observation_group_evidence");
        var hasAnyEvidenceTable = hasObsEvidenceTable || hasEvidenceTable;
        if (pools.Count > 0 && hasAnyEvidenceTable)
        {
            var evObsClause = filterPostRevocationOnly ? " AND o.observation_id > $minObsId" : "";
            string geminiCheckSql;
            if (hasObsEvidenceTable && hasEvidenceTable)
            {
                geminiCheckSql = """
                    (EXISTS (SELECT 1 FROM observation_group_evidence oe WHERE oe.observation_id = g.obs_id AND oe.is_gemini = 1)
                      AND NOT EXISTS (SELECT 1 FROM observation_group_evidence oe WHERE oe.observation_id = g.obs_id AND oe.is_gemini = 0))
                    OR
                    (NOT EXISTS (SELECT 1 FROM observation_group_evidence oe WHERE oe.observation_id = g.obs_id)
                      AND EXISTS (SELECT 1 FROM pool_group_evidence pe WHERE pe.binding_id = g.binding_id AND pe.checked_at = g.checked_at AND pe.is_gemini = 1)
                      AND NOT EXISTS (SELECT 1 FROM pool_group_evidence pe WHERE pe.binding_id = g.binding_id AND pe.checked_at = g.checked_at AND pe.is_gemini = 0))
                    """;
            }
            else if (hasObsEvidenceTable)
            {
                geminiCheckSql = """
                    EXISTS (SELECT 1 FROM observation_group_evidence oe WHERE oe.observation_id = g.obs_id AND oe.is_gemini = 1)
                      AND NOT EXISTS (SELECT 1 FROM observation_group_evidence oe WHERE oe.observation_id = g.obs_id AND oe.is_gemini = 0)
                    """;
            }
            else
            {
                geminiCheckSql = """
                    EXISTS (SELECT 1 FROM pool_group_evidence pe WHERE pe.binding_id = g.binding_id AND pe.checked_at = g.checked_at AND pe.is_gemini = 1)
                      AND NOT EXISTS (SELECT 1 FROM pool_group_evidence pe WHERE pe.binding_id = g.binding_id AND pe.checked_at = g.checked_at AND pe.is_gemini = 0)
                    """;
            }

            var evSql = $"""
                SELECT g.binding_id, g.checked_at,
                       CASE WHEN g.obs_count = 1 AND ({geminiCheckSql})
                            THEN 1 ELSE 0 END AS is_gemini
                FROM (
                    SELECT o.binding_id, o.checked_at,
                           COUNT(DISTINCT o.observation_id) AS obs_count,
                           MIN(o.observation_id) AS obs_id
                    FROM ag_quota_observation o
                    JOIN ag_pool_binding b ON b.binding_id = o.binding_id
                    WHERE b.source_slot = $slot AND b.instance_id = $id
                      AND b.group_name IS NULL AND o.checked_at <= $asOf{evObsClause}
                    GROUP BY o.binding_id, o.checked_at
                ) g;
                """;
            var evParams = filterPostRevocationOnly
                ? new (string Name, object? Value)[]
                {
                    ("$slot", source.Source.Slot), ("$id", instance.Id), ("$asOf", effectiveAsOf.UtcTicks), ("$minObsId", revokedThroughObsId)
                }
                : new (string Name, object? Value)[]
                {
                    ("$slot", source.Source.Slot), ("$id", instance.Id), ("$asOf", effectiveAsOf.UtcTicks)
                };
            using var evQuery = Sql(db, source.Transaction, evSql, evParams);
            using var evReader = evQuery.ExecuteReader();
            while (evReader.Read())
            {
                var bid = evReader.GetInt64(0);
                var checkedAt = evReader.GetInt64(1);
                var isGem = evReader.GetInt64(2) == 1;
                pointEvidence[(bid, checkedAt)] = isGem;
                if (isGem) bindingHasGemini.Add(bid);
                else bindingHasOther.Add(bid);
            }
        }

        var liveWindows = new Dictionary<AgPoolIdentity, AgCacheWindow>();
        if (!instanceRevoked)
        {
            foreach (var window in instance.Windows) liveWindows[window.Pool] = window;
        }

        var result = new List<AgPool>(pools.Count);
        foreach (var (bindingId, (identity, rows)) in pools)
        {
            var allPoints = Collapse(rows).ToArray();
            var latestOverall = allPoints[^1];
            var hasLive = liveWindows.TryGetValue(identity, out var liveWindow);

            if (identity.Group is not null)
            {
                var indexed = allPoints.Select((p, idx) => (Point: p, Index: idx)).ToArray();
                result.Add(BuildPool(bindingId, identity, indexed, latestOverall,
                    hasLive, liveWindow, verifiedGemini: false, hasMixedEvidence: false,
                    requireGeminiFilter: null, poolKeySuffix: null));
                continue;
            }

            bool IsProvenGemini(Row p) =>
                !p.Conflict
                && pointEvidence.TryGetValue((bindingId, p.At), out var proven) && proven
                && !(hasLive && instance.CheckedAt?.UtcTicks == p.At && !liveWindow!.GeminiById);

            var geminiIndexed = allPoints.Select((p, idx) => (Point: p, Index: idx))
                .Where(x => IsProvenGemini(x.Point)).ToArray();
            var otherIndexed = allPoints.Select((p, idx) => (Point: p, Index: idx))
                .Where(x => !IsProvenGemini(x.Point)).ToArray();
            var hasMixed = (bindingHasGemini.Contains(bindingId) && bindingHasOther.Contains(bindingId))
                || (geminiIndexed.Length > 0 && otherIndexed.Length > 0);

            if (!hasMixed)
            {
                var pureGemini = geminiIndexed.Length == allPoints.Length && geminiIndexed.Length > 0;
                result.Add(BuildPool(bindingId, identity, pureGemini ? geminiIndexed : otherIndexed, latestOverall,
                    hasLive, liveWindow, verifiedGemini: pureGemini, hasMixedEvidence: false,
                    requireGeminiFilter: hasAnyEvidenceTable ? pureGemini : null, poolKeySuffix: null));
            }
            else
            {
                if (geminiIndexed.Length > 0)
                {
                    result.Add(BuildPool(bindingId, identity, geminiIndexed, latestOverall,
                        hasLive, liveWindow, verifiedGemini: true, hasMixedEvidence: true,
                        requireGeminiFilter: true, poolKeySuffix: ":gemini"));
                }
                if (otherIndexed.Length > 0)
                {
                    result.Add(BuildPool(bindingId, identity, otherIndexed, latestOverall,
                        hasLive, liveWindow, verifiedGemini: false, hasMixedEvidence: true,
                        requireGeminiFilter: false, poolKeySuffix: null));
                }
            }
        }
        return [.. result];

        AgPool BuildPool(
            long bindingId,
            AgPoolIdentity identity,
            (Row Point, int Index)[] indexed,
            Row latestOverall,
            bool hasLive,
            AgCacheWindow? liveWindow,
            bool verifiedGemini,
            bool hasMixedEvidence,
            bool? requireGeminiFilter,
            string? poolKeySuffix)
        {
            var latest = indexed[^1].Point;
            var ownsLatest = latest.At == latestOverall.At;
            var poolReasons = new List<string> { "no_proven_binding", "no_scale" };
            AgPoint? current = null;
            var liveMatchesPartition = hasLive && ownsLatest && (!verifiedGemini || liveWindow!.GeminiById);
            var state = instanceRevoked || !IsPostRevocation(latest) ? "unavailable"
                : latest.Conflict ? "conflict"
                : !liveMatchesPartition || !latest.Used.HasValue ? "unavailable"
                : asOf.UtcTicks - latest.At > Freshness.Ticks ? "stale"
                : latest.Reset <= asOf.UtcTicks ? "expired" : null;
            if (state is null)
            {
                current = DisplayPoint(latest);
                expiry.Add(Expires(current));
            }
            else poolReasons.Add(state);

            bool InHistory(long atTicks) =>
                atTicks >= from.UtcTicks
                && (includeSkewedInHistory ? atTicks <= historyUpperTicks : atTicks < historyUpperTicks);

            var history = indexed.Where(x => InHistory(x.Point.At)).Select(x => DisplayPoint(x.Point)).ToArray();
            var edges = indexed.Zip(indexed.Skip(1))
                .Where(pair => InHistory(pair.Second.Point.At))
                .Select(pair =>
                {
                    var interrupted = pair.Second.Index != pair.First.Index + 1;
                    var kind = interrupted ? "gap" : Classify(pair.First.Point, pair.Second.Point);
                    return new AgEdge(DisplayInstant(pair.First.Point.At), DisplayInstant(pair.Second.Point.At), kind,
                        kind is "rise" or "flat" or "fall_unverified" ? pair.Second.Point.Used - pair.First.Point.Used : null);
                }).ToArray();

            var poolKey = Digest(string.Create(CultureInfo.InvariantCulture,
                $"pool:{publicKey}:{identity.Label.Length}:{identity.Label}:{identity.Group?.Length ?? -1}:{identity.Group}:{identity.Seconds}{poolKeySuffix}"));

            AgPoint? lastPoint = null;
            bool cardEligible;
            if (instanceRevoked)
            {
                cardEligible = false;
            }
            else
            {
                var lastRow = indexed.Select(x => x.Point)
                    .LastOrDefault(p => p.Used.HasValue && p.At <= effectiveAsOf.UtcTicks && IsPostRevocation(p))
                    ?? LastWithNumber(bindingId, requireGeminiFilter);
                lastPoint = lastRow is { } known ? DisplayPoint(known) : null;
                cardEligible = revokedThroughObsId == 0 || current is not null || lastPoint is not null;
            }

            return new AgPool(
                poolKey,
                identity.Label,
                verifiedGemini ? "Gemini Models" : identity.Group,
                identity.Seconds,
                verifiedGemini ? "t3_cache_window_id" : identity.Mapping,
                current,
                history,
                edges,
                Sorted(poolReasons))
            {
                Last = lastPoint,
                CardEligible = cardEligible,
                HasMixedEvidence = hasMixedEvidence
            };
        }

        // Only for a pool without any number in what is shown. Two active rows of one moment
        // (including numeric + missing) are a conflict and yield no reading.
        Row? LastWithNumber(long binding, bool? requireGemini)
        {
            string evidencePredicateSql;
            if (hasObsEvidenceTable && hasEvidenceTable)
            {
                evidencePredicateSql = """
                    (EXISTS (SELECT 1 FROM observation_group_evidence oe WHERE oe.observation_id = o.observation_id AND oe.is_gemini = 1)
                      AND NOT EXISTS (SELECT 1 FROM observation_group_evidence oe WHERE oe.observation_id = o.observation_id AND oe.is_gemini = 0))
                    OR
                    (NOT EXISTS (SELECT 1 FROM observation_group_evidence oe WHERE oe.observation_id = o.observation_id)
                      AND EXISTS (SELECT 1 FROM pool_group_evidence pe WHERE pe.binding_id = o.binding_id AND pe.checked_at = o.checked_at AND pe.is_gemini = 1)
                      AND NOT EXISTS (SELECT 1 FROM pool_group_evidence pe WHERE pe.binding_id = o.binding_id AND pe.checked_at = o.checked_at AND pe.is_gemini = 0))
                    """;
            }
            else if (hasObsEvidenceTable)
            {
                evidencePredicateSql = """
                    EXISTS (SELECT 1 FROM observation_group_evidence oe WHERE oe.observation_id = o.observation_id AND oe.is_gemini = 1)
                      AND NOT EXISTS (SELECT 1 FROM observation_group_evidence oe WHERE oe.observation_id = o.observation_id AND oe.is_gemini = 0)
                    """;
            }
            else if (hasEvidenceTable)
            {
                evidencePredicateSql = """
                    EXISTS (SELECT 1 FROM pool_group_evidence pe WHERE pe.binding_id = o.binding_id AND pe.checked_at = o.checked_at AND pe.is_gemini = 1)
                      AND NOT EXISTS (SELECT 1 FROM pool_group_evidence pe WHERE pe.binding_id = o.binding_id AND pe.checked_at = o.checked_at AND pe.is_gemini = 0)
                    """;
            }
            else
            {
                evidencePredicateSql = "0";
            }

            var evidenceClause = requireGemini switch
            {
                true => $" AND ({evidencePredicateSql})",
                false => $" AND NOT ({evidencePredicateSql})",
                null => ""
            };
            var oRevocationClause = revokedThroughObsId > 0 ? " AND o.observation_id > $minObsId" : "";
            var o2RevocationClause = revokedThroughObsId > 0 ? " AND o2.observation_id > $minObsId" : "";
            var lastSql = $"""
                SELECT o.observation_id,o.checked_at,o.used_percent,o.reset_at FROM ag_quota_observation o
                WHERE o.binding_id=$id AND o.checked_at <= $asOf AND o.used_percent IS NOT NULL
                {oRevocationClause}{evidenceClause}
                AND NOT EXISTS (
                    SELECT 1 FROM ag_quota_observation o2
                    WHERE o2.binding_id = o.binding_id
                      AND o2.checked_at = o.checked_at
                      AND o2.observation_id <> o.observation_id{o2RevocationClause}
                )
                ORDER BY o.checked_at DESC LIMIT 1;
                """;
            var lastParams = revokedThroughObsId > 0
                ? new (string Name, object? Value)[]
                {
                    ("$id", binding), ("$asOf", effectiveAsOf.UtcTicks), ("$minObsId", revokedThroughObsId)
                }
                : new (string Name, object? Value)[]
                {
                    ("$id", binding), ("$asOf", effectiveAsOf.UtcTicks)
                };
            using var lastQuery = Sql(db, source.Transaction, lastSql, lastParams);
            using var reader = lastQuery.ExecuteReader();
            return reader.Read() ? ReadRow(reader, 0) : null;
        }
    }

    private static bool HasTable(SqliteConnection db, SqliteTransaction? tx, string name)
    {
        using var check = Sql(db, tx, "SELECT 1 FROM sqlite_schema WHERE type='table' AND name=$name;", ("$name", name));
        return check.ExecuteScalar() is not null;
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

    internal static string Classify(AgPoint left, AgPoint right) =>
        Classify(left.State == "conflict", left.CheckedAt.UtcTicks, left.UsedPercent, left.ResetAt?.UtcTicks,
            right.State == "conflict", right.CheckedAt.UtcTicks, right.UsedPercent, right.ResetAt?.UtcTicks);

    private static string Classify(Row left, Row right) =>
        Classify(left.Conflict, left.At, left.Used, left.Reset,
            right.Conflict, right.At, right.Used, right.Reset);

    private static string Classify(bool leftConflict, long leftAt, double? leftUsed, long? leftReset,
        bool rightConflict, long rightAt, double? rightUsed, long? rightReset)
    {
        if (leftConflict || rightConflict || leftUsed is null || rightUsed is null
            || leftReset is not { } a || rightReset is not { } b || rightAt - leftAt > Freshness.Ticks)
            return "gap";
        if (Math.Abs(b - a) > ResetJitter.Ticks) return "reset_changed";
        if (rightAt >= Math.Min(a, b)) return "gap";
        return rightUsed > leftUsed ? "rise" : rightUsed < leftUsed ? "fall_unverified" : "flat";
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
          window_seconds INTEGER CHECK(window_seconds > 0),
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
          window_seconds INTEGER CHECK(window_seconds > 0),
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
          window_seconds INTEGER CHECK(window_seconds > 0),
          status TEXT NOT NULL CHECK(status IN ('observed','missing')),
          mapping_source TEXT NOT NULL CHECK(mapping_source IN ('t3_cache_group_label','t3_cache_label')),
          kind TEXT NOT NULL CHECK(kind IN ('rise','flat','fall_unverified','reset_changed','gap')),
          PRIMARY KEY(left_id,right_id),
          CHECK(left_id<>right_id)
        );
        CREATE TABLE IF NOT EXISTS pool_group_evidence(
          binding_id INTEGER NOT NULL REFERENCES ag_pool_binding(binding_id),
          checked_at INTEGER NOT NULL CHECK(checked_at>=0),
          is_gemini INTEGER NOT NULL CHECK(is_gemini IN (0,1)),
          PRIMARY KEY(binding_id,checked_at,is_gemini)
        );
        CREATE INDEX IF NOT EXISTS pool_group_evidence_binding_time
        ON pool_group_evidence(binding_id,checked_at DESC);
        CREATE TABLE IF NOT EXISTS observation_group_evidence(
          observation_id INTEGER NOT NULL REFERENCES ag_quota_observation(observation_id),
          is_gemini INTEGER NOT NULL CHECK(is_gemini IN (0,1)),
          PRIMARY KEY(observation_id,is_gemini)
        );
        CREATE TABLE IF NOT EXISTS instance_identity_event(
          event_id INTEGER PRIMARY KEY,
          source_slot TEXT NOT NULL CHECK(length(source_slot)=64 AND source_slot NOT GLOB '*[^0-9a-f]*'),
          instance_id TEXT NOT NULL CHECK(length(instance_id) BETWEEN 1 AND 128),
          kind TEXT NOT NULL CHECK(kind IN ('revoked','verified')),
          max_observation_id INTEGER NOT NULL CHECK(max_observation_id>=0),
          checked_at INTEGER CHECK(checked_at IS NULL OR checked_at>=0),
          reason TEXT NOT NULL CHECK(length(trim(reason))>0)
        );
        CREATE INDEX IF NOT EXISTS instance_identity_event_lookup
        ON instance_identity_event(source_slot,instance_id,event_id DESC);
        CREATE TRIGGER IF NOT EXISTS pool_group_evidence_bu BEFORE UPDATE ON pool_group_evidence
        BEGIN SELECT RAISE(ABORT,'pool_group_evidence_bu append-only'); END;
        CREATE TRIGGER IF NOT EXISTS pool_group_evidence_bd BEFORE DELETE ON pool_group_evidence
        BEGIN SELECT RAISE(ABORT,'pool_group_evidence_bd append-only'); END;
        CREATE TRIGGER IF NOT EXISTS observation_group_evidence_bu BEFORE UPDATE ON observation_group_evidence
        BEGIN SELECT RAISE(ABORT,'observation_group_evidence_bu append-only'); END;
        CREATE TRIGGER IF NOT EXISTS observation_group_evidence_bd BEFORE DELETE ON observation_group_evidence
        BEGIN SELECT RAISE(ABORT,'observation_group_evidence_bd append-only'); END;
        CREATE TRIGGER IF NOT EXISTS instance_identity_event_bu BEFORE UPDATE ON instance_identity_event
        BEGIN SELECT RAISE(ABORT,'instance_identity_event_bu append-only'); END;
        CREATE TRIGGER IF NOT EXISTS instance_identity_event_bd BEFORE DELETE ON instance_identity_event
        BEGIN SELECT RAISE(ABORT,'instance_identity_event_bd append-only'); END;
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

    private const string MigrateLegacyWindowConstraintsSql = """
        CREATE TABLE ag_pool_binding_new(
          binding_id INTEGER PRIMARY KEY,
          source_slot TEXT NOT NULL CHECK(length(source_slot)=64 AND source_slot NOT GLOB '*[^0-9a-f]*'),
          instance_id TEXT NOT NULL CHECK(length(instance_id) BETWEEN 1 AND 128),
          pool_name TEXT NOT NULL CHECK(length(trim(pool_name))>0),
          group_name TEXT CHECK(group_name IS NULL OR length(trim(group_name))>0),
          window_seconds INTEGER CHECK(window_seconds > 0),
          status TEXT NOT NULL CHECK(status IN ('observed','missing')),
          mapping_source TEXT NOT NULL CHECK(mapping_source IN ('t3_cache_group_label','t3_cache_label')),
          CHECK((group_name IS NOT NULL)=(mapping_source='t3_cache_group_label'))
        );
        CREATE TABLE ag_quota_observation_new(
          observation_id INTEGER PRIMARY KEY,
          binding_id INTEGER NOT NULL REFERENCES ag_pool_binding(binding_id),
          checked_at INTEGER NOT NULL CHECK(checked_at>=0),
          window_seconds INTEGER CHECK(window_seconds > 0),
          status TEXT NOT NULL CHECK(status IN ('observed','missing')),
          mapping_source TEXT NOT NULL CHECK(mapping_source IN ('t3_cache_group_label','t3_cache_label')),
          used_percent REAL CHECK(used_percent BETWEEN 0 AND 100),
          reset_at INTEGER CHECK(reset_at IS NULL OR reset_at>=0),
          CHECK((status='observed')=(used_percent IS NOT NULL))
        );
        CREATE TABLE ag_quota_transition_new(
          left_id INTEGER NOT NULL REFERENCES ag_quota_observation(observation_id),
          right_id INTEGER NOT NULL REFERENCES ag_quota_observation(observation_id),
          window_seconds INTEGER CHECK(window_seconds > 0),
          status TEXT NOT NULL CHECK(status IN ('observed','missing')),
          mapping_source TEXT NOT NULL CHECK(mapping_source IN ('t3_cache_group_label','t3_cache_label')),
          kind TEXT NOT NULL CHECK(kind IN ('rise','flat','fall_unverified','reset_changed','gap')),
          PRIMARY KEY(left_id,right_id),
          CHECK(left_id<>right_id)
        );
        INSERT INTO ag_pool_binding_new(binding_id,source_slot,instance_id,pool_name,group_name,window_seconds,status,mapping_source)
        SELECT binding_id,source_slot,instance_id,pool_name,group_name,window_seconds,status,mapping_source FROM ag_pool_binding;
        INSERT INTO ag_quota_observation_new(observation_id,binding_id,checked_at,window_seconds,status,mapping_source,used_percent,reset_at)
        SELECT observation_id,binding_id,checked_at,window_seconds,status,mapping_source,used_percent,reset_at FROM ag_quota_observation;
        INSERT INTO ag_quota_transition_new(left_id,right_id,window_seconds,status,mapping_source,kind)
        SELECT left_id,right_id,window_seconds,status,mapping_source,kind FROM ag_quota_transition;
        DROP TABLE ag_quota_transition;
        DROP TABLE ag_quota_observation;
        DROP TABLE ag_pool_binding;
        ALTER TABLE ag_pool_binding_new RENAME TO ag_pool_binding;
        ALTER TABLE ag_quota_observation_new RENAME TO ag_quota_observation;
        ALTER TABLE ag_quota_transition_new RENAME TO ag_quota_transition;
        """;
}

