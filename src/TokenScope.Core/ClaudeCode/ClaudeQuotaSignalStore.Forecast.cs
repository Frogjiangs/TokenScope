using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.ClaudeCode.Forecast;

namespace TokenScope.Core.ClaudeCode;

public sealed partial class ClaudeQuotaSignalStore
{
    // One read transaction (or WAL data_version-fenced parallel snapshot group)
    // for the links, decisions, readings and charges. Never send the local
    // projection, aliases table, or complete handles over HTTP.
    internal async Task<ClaudeForecastInput> ReadForecastInputAsync(
        DateTimeOffset generatedAt, DateTimeOffset recordedThrough, bool live, CancellationToken token,
        bool requireCurrent = false)
    {
        var t = generatedAt.ToUniversalTime();
        var k = recordedThrough.ToUniversalTime();
        if (k < t || live && k != t)
            throw new ArgumentException("Live inputs require one clock. A replay may only look forward in receipt time.");
        var input = new ClaudeForecastInput(t, k) { Live = live };
        var bindings = ForecastBindings;
        if (bindings is null) return input;

        await using var group = await OpenSnapshotGroupAsync(4, token);
        var db = new NativeRead(group.Primary.Db, group.Primary.Tx, t, k, bindings.Identities);
        List<ClaudeIdentityLink> links;
        List<ClaudeIdentityBridge> bridges;
        List<ClaudePlanFact> profiles;
        List<ClaudeReadingFact> readings;
        List<(ClaudeSideFact Fact, string Session)> side;
        NativeRead.Meter meter;
        if (group.Parallel is { Length: 3 } extra)
        {
            var metaTask = Task.Run(async () =>
            {
                var l = await db.LinksAsync(token);
                var b = await db.BridgesAsync(l, live || requireCurrent ? bindings.Logins : null, token);
                var (p, r) = await db.SignalsAsync(l, token);
                var s = await db.SideAsync(live, token);
                return (l, b, p, r, s);
            }, token);
            var meterTask = new NativeRead(extra[0].Db, extra[0].Tx, t, k, bindings.Identities)
                .ResponsesParallelAsync(
                    new NativeRead(extra[1].Db, extra[1].Tx, t, k, bindings.Identities),
                    new NativeRead(extra[2].Db, extra[2].Tx, t, k, bindings.Identities),
                    includeMessages: false,
                    token);
            await Task.WhenAll(metaTask, meterTask);
            (links, bridges, profiles, readings, side) = await metaTask;
            meter = await meterTask;
        }
        else
        {
            links = await db.LinksAsync(token);
            bridges = await db.BridgesAsync(links, live || requireCurrent ? bindings.Logins : null, token);
            (profiles, readings) = await db.SignalsAsync(links, token);
            meter = await db.ResponsesAsync(token);
            side = await db.SideAsync(live, token);
        }
        await group.CommitAsync(token);
        return input with
        {
            Links = links, Bridges = bridges, Profiles = profiles, Readings = readings,
            Calls = meter.Calls, Decisions = meter.Decisions,
            SideCalls = side.ConvertAll(call => NativeRead.Estimated(call.Fact, meter.Main.GetValueOrDefault(call.Session)))
        };
    }

    internal readonly record struct PinnedSnapshot(SqliteConnection Db, SqliteTransaction Tx) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await Tx.DisposeAsync();
            await Db.DisposeAsync();
        }
    }

    internal sealed class SnapshotGroup(PinnedSnapshot primary, PinnedSnapshot[]? parallel) : IAsyncDisposable
    {
        public PinnedSnapshot Primary { get; } = primary;
        public PinnedSnapshot[]? Parallel { get; } = parallel;

        public async Task CommitAsync(CancellationToken token)
        {
            await Primary.Tx.CommitAsync(token);
            if (Parallel is not null)
            {
                foreach (var snap in Parallel)
                    await snap.Tx.CommitAsync(token);
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Parallel is not null)
            {
                foreach (var snap in Parallel)
                    await snap.DisposeAsync();
            }
            await Primary.DisposeAsync();
        }
    }

    internal async Task<SnapshotGroup> OpenSnapshotGroupAsync(int count, CancellationToken token)
    {
        bool canParallel = count > 1
            && !_readOnlyConnectionString.Contains(":memory:", StringComparison.OrdinalIgnoreCase)
            && !_readOnlyConnectionString.Contains("Mode=Memory", StringComparison.OrdinalIgnoreCase);

        if (!canParallel)
        {
            var singleDb = await OpenAsync(token, readOnly: true);
            try
            {
                return new SnapshotGroup(await PinReadSnapshotAsync(singleDb, token), null);
            }
            catch
            {
                await singleDb.DisposeAsync();
                throw;
            }
        }

        await using var observer = await OpenAsync(token, readOnly: true);
        var connections = new List<SqliteConnection>(count);
        var pinned = new List<PinnedSnapshot>(count);
        try
        {
            for (int i = 0; i < count; i++)
                connections.Add(await OpenAsync(token, readOnly: true));

            var before = await ReadDataVersionAsync(observer, token);
            for (int i = 0; i < count; i++)
                pinned.Add(await PinReadSnapshotAsync(connections[i], token));
            var unchanged = before == await ReadDataVersionAsync(observer, token);

            if (unchanged)
                return new SnapshotGroup(pinned[0], pinned.Skip(1).ToArray());

            for (int i = 1; i < pinned.Count; i++)
                await pinned[i].DisposeAsync();
            return new SnapshotGroup(pinned[0], null);
        }
        catch
        {
            foreach (var p in pinned)
                await p.DisposeAsync();
            for (int i = pinned.Count; i < connections.Count; i++)
                await connections[i].DisposeAsync();
            throw;
        }
    }

    private static async Task<PinnedSnapshot> PinReadSnapshotAsync(SqliteConnection db, CancellationToken token)
    {
        var tx = db.BeginTransaction(deferred: true);
        try
        {
            await using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            // BEGIN DEFERRED alone has not established the WAL read snapshot.
            cmd.CommandText = "SELECT rowid FROM sqlite_schema LIMIT 1;";
            await cmd.ExecuteScalarAsync(token);
            return new PinnedSnapshot(db, tx);
        }
        catch
        {
            await tx.DisposeAsync();
            throw;
        }
    }

    private static async Task<long> ReadDataVersionAsync(SqliteConnection db, CancellationToken token)
    {
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "PRAGMA data_version;";
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(token));
    }

    private sealed partial class NativeRead(
        SqliteConnection connection, SqliteTransaction tx,
        DateTimeOffset t, DateTimeOffset k, ClaudeIdentityDirectory identities, DateTimeOffset? since = null,
        IReadOnlyCollection<long>? only = null, IReadOnlyCollection<long>? signals = null)
    {
        // The responses of the period, or those of them with one of these numbers.
        private readonly string _period = only is null ? "m.observed_at >= $since AND m.observed_at <= $t"
            : "m.rowid IN (SELECT value FROM json_each($only)) AND +m.observed_at >= $since AND +m.observed_at <= $t";

        private SqliteCommand Query(string sql)
        {
            var command = connection.CreateCommand();
            command.Transaction = tx;
            command.CommandText = sql;
            if (sql.Contains("$t", StringComparison.Ordinal))
                command.Parameters.AddWithValue("$t", ClaudeQuotaSignalKeys.Format(t));
            if (sql.Contains("$k", StringComparison.Ordinal))
                command.Parameters.AddWithValue("$k", ClaudeQuotaSignalKeys.Format(k));
            if (sql.Contains("$since", StringComparison.Ordinal))
                command.Parameters.AddWithValue("$since", ClaudeQuotaSignalKeys.Format(since ?? DateTimeOffset.MinValue));
            if (sql.Contains("$only", StringComparison.Ordinal))
                command.Parameters.AddWithValue("$only", $"[{string.Join(',', only!)}]");
            if (sql.Contains("$signals", StringComparison.Ordinal))
                command.Parameters.AddWithValue("$signals", $"[{string.Join(',', signals!)}]");
            return command;
        }

        private static DateTimeOffset Time(SqliteDataReader row, int index) =>
            ClaudeQuotaSignalKeys.ParseTime(row.GetString(index));

        private static string? Instance(string? name) =>
            ClaudeQuotaSignalKeys.SafeLabel(name) is { } safe
                ? "channel-" + ClaudeQuotaSignalKeys.ShortHash("claude-instance:" + safe) : null;

        private static string? Alias(string? value) => value?.Trim().ToLowerInvariant() switch
        {
            "school" or "机构" => "school",
            "personal" or "个人" => "personal",
            _ => null
        };

        /// <param name="after">Only those stored after the one with this number.</param>
        internal async Task<List<ClaudeIdentityLink>> LinksAsync(CancellationToken token, long? after = null)
        {
            await using var command = Query($"""
                SELECT instance,account_key,org_key,action,at,recorded_at,rule_version,evidence
                FROM claude_instance_account_links WHERE at <= $t AND recorded_at <= $k {(after is { } last ? $"AND rowid > {last}" : "")}
                ORDER BY at, recorded_at, action DESC;
                """);
            await using var rows = await command.ExecuteReaderAsync(token);
            var result = new List<ClaudeIdentityLink>();
            while (await rows.ReadAsync(token))
            {
                if (Instance(rows.GetString(0)) is not { } instance) continue;
                var acct = identities.Resolve(ClaudeIdentityKind.Account, rows.GetString(1));
                var org = identities.Resolve(ClaudeIdentityKind.Organization, rows.GetString(2));
                // An unresolved boundary must not let the previous login extend
                // through it. No valid reading can join this isolated identity.
                var action = rows.GetString(3);
                var at = rows.GetString(4);
                var rule = rows.GetString(6);
                var key = ClaudeQuotaSignalKeys.Digest(string.Join('|', "claude-link", instance,
                    rows.GetString(1), rows.GetString(2), action, at, rule, rows.GetString(7)));
                result.Add(new ClaudeIdentityLink(key, instance, acct ?? "", org ?? "", action,
                    Time(rows, 4), Time(rows, 5), rule));
            }
            return result;
        }

        internal async Task<List<ClaudeIdentityBridge>> BridgesAsync(
            List<ClaudeIdentityLink> links, NativeLogin[]? current, CancellationToken token)
        {
            await using var command = Query(
                "SELECT value FROM cc_meta WHERE key='setting.desktop_account_labels';");
            var configured = new Dictionary<string, string>(StringComparer.Ordinal);
            if (await command.ExecuteScalarAsync(token) is string json)
            {
                try
                {
                    var labels = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
                    foreach (var (scope, label) in labels ?? [])
                        if (identities.NativeAccount(scope) is { } acct && Alias(label) is { } alias)
                            configured[acct] = alias;
                }
                catch (JsonException) { /* No explicit aliases; full verified handles still work. */ }
            }
            var logins = new List<ClaudeIdentityLink>();
            foreach (var stream in links.GroupBy(x => x.Instance))
            {
                var edge = stream.Where(x => x.At == stream.Last().At).ToArray();
                var last = edge[0];
                if (last.AccountKey.Length == 0 || last.OrgKey.Length == 0
                    || edge.Any(x => x.AccountKey != last.AccountKey || x.OrgKey != last.OrgKey)
                    || last.At < t && edge.Any(x => x.Action == "close")
                    || current is not null && !current.Any(x => Instance(x.Instance) == last.Instance
                        && x.AccountKey == last.AccountKey && x.OrgKey == last.OrgKey)) continue;
                logins.Add(last);
            }
            var bridges = new List<ClaudeIdentityBridge>();
            foreach (var account in logins.GroupBy(x => x.AccountKey))
            {
                if (account.Select(x => x.OrgKey).Distinct().Skip(1).Any()
                    || identities.AccountHandle(account.Key) is not { } native) continue;
                var alias = configured.GetValueOrDefault(account.Key);
                if (alias is not null && configured.Values.Count(x => x == alias) != 1) alias = null;
                var slot = 0;
                foreach (var link in account.OrderBy(x => x.Instance, StringComparer.Ordinal))
                {
                    var scope = alias ?? $"account-{account.Key}-{++slot}";
                    bridges.Add(new ClaudeIdentityBridge(scope, link.Instance, link.AccountKey, link.OrgKey, native));
                    alias = null;
                }
            }
            return bridges;
        }

        internal async Task<(List<ClaudePlanFact>, List<ClaudeReadingFact>)> SignalsAsync(
            List<ClaudeIdentityLink> links, CancellationToken token)
        {
            await using var command = Query($"""
                SELECT o.observation_key, o.source, o.instance, o.observed_at, o.ingested_at,
                       o.plan_type, o.rate_limit_tier, o.event_status, o.account_check, o.extra_json,
                       d.account_key, d.org_key, d.reason, d.recorded_at, d.id,
                       r.reading_key, r.limit_scope, r.scope_model, r.used_percent, r.resets_at_raw,
                       r.resets_at, r.is_active, r.resolution_points, r.rounding, r.extra_json, r.window_status,
                       o.event_limit_type
                FROM cc_quota_observations o
                LEFT JOIN claude_signal_decisions d ON d.id=(
                    SELECT id FROM claude_signal_decisions
                    WHERE event_key=o.observation_key AND recorded_at <= $k ORDER BY id DESC LIMIT 1)
                LEFT JOIN cc_quota_readings r USING(observation_key)
                WHERE o.observed_at <= $t AND o.ingested_at <= $k
                  AND {(signals is null ? "(o.observed_at >= $since OR o.source='claude_config_profile')" : "o.rowid IN (SELECT value FROM json_each($signals))")}
                ORDER BY o.observed_at, o.observation_key, r.reading_key;
                """);
            await using var row = await command.ExecuteReaderAsync(token);
            var profiles = new List<ClaudePlanFact>();
            var readings = new List<ClaudeReadingFact>();
            while (await row.ReadAsync(token))
            {
                var key = row.GetString(0);
                var source = row.GetString(1);
                var channel = NullableString(row, 2);
                var sourceChannel = channel;
                var at = Time(row, 3);
                var recorded = Time(row, 4);
                var plan = NullableString(row, 5);
                var tier = NullableString(row, 6);
                var account = identities.Resolve(ClaudeIdentityKind.Account, NullableString(row, 10));
                var org = identities.Resolve(ClaudeIdentityKind.Organization, NullableString(row, 11));
                DateTimeOffset? proof = row.IsDBNull(13) ? null : Time(row, 13);
                var blocked = account is null || org is null || !row.IsDBNull(12) || proof is null;
                if (source is ClaudeQuotaSources.ClaudeConfigCache or ClaudeQuotaSources.ClaudeConfigProfile)
                    channel = channel?.StartsWith("t3:", StringComparison.Ordinal) == true ? channel[3..] : null;
                var instance = Instance(channel);
                if (instance is null && !blocked)
                {
                    // A resolved non-instance reading needs a unique agreeing
                    // event-time channel; the current login is not a substitute.
                    var options = links.Where(x => x.At <= at).GroupBy(x => x.Instance).Where(g =>
                    {
                        var edge = g.Last().At;
                        return g.Where(x => x.At == edge).All(x => x.AccountKey == account && x.OrgKey == org
                            && (edge == at || x.Action == "open"));
                    }).Select(g => g.Key).Take(2).ToArray();
                    instance = options.Length == 1 ? options[0] : null;
                }
                if (source == ClaudeQuotaSources.ClaudeConfigProfile)
                {
                    if (!blocked && instance is not null && row.IsDBNull(8) && plan is not null && tier is not null)
                        profiles.Add(new ClaudePlanFact(key, instance, account!, org!, plan, tier,
                            at, proof > recorded ? proof : recorded,
                            SourceChannel: sourceChannel ?? "", IngestedAt: recorded));
                    continue;
                }
                if (row.IsDBNull(15) || row.GetString(16) is not
                    (ClaudeQuotaScopes.FiveHour or ClaudeQuotaScopes.WeeklyAll or ClaudeQuotaScopes.WeeklyScoped))
                    continue;
                var kind = row.GetString(16);
                var origin = source switch
                {
                    ClaudeQuotaSources.T3ProviderLog or ClaudeQuotaSources.T3SeedCsv => "S1",
                    ClaudeQuotaSources.ClaudeConfigCache => "S2",
                    ClaudeQuotaSources.DesktopPlanHistory => "S3",
                    ClaudeQuotaSources.TranscriptLimitEvent => "S4",
                    _ => null
                };
                if (origin is null) continue;
                var reset = ClaudeQuotaSignalKeys.ParseResets(NullableString(row, 19))
                    ?? (row.IsDBNull(20) ? (DateTimeOffset?)null : Time(row, 20));
                var extra = source == ClaudeQuotaSources.ClaudeConfigCache
                    ? ParseExtras(NullableString(row, 9), NullableString(row, 24)) : default;
                readings.Add(new ClaudeReadingFact(row.GetString(15), key, origin, instance ?? "", at,
                    recorded, kind, reset, row.IsDBNull(18) ? null : row.GetDouble(18))
                {
                    AccountKey = account, OrgKey = org, Plan = plan,
                    Scope = NullableString(row, 17) is { } model ? "model:" + model : null,
                    LimitIndex = extra.Index, IsActive = row.IsDBNull(21) ? null : row.GetBoolean(21),
                    AllowanceWeekly = extra.Allowance, UsedWeekly = extra.Used,
                    Channels = kind == ClaudeQuotaScopes.WeeklyAll ? extra.Channels : null,
                    Step = row.IsDBNull(22) ? null : row.GetDouble(22), Rounding = NullableString(row, 23),
                    ProofVisibleAt = proof, Quarantined = blocked || instance is null,
                    Rejected = NullableString(row, 25) == "rejected" || NullableString(row, 7) == "rejected"
                        && (origin == "S4" || ClaudeQuotaScopes.Normalize(NullableString(row, 26)) == kind),
                    Revision = row.IsDBNull(14) ? null : row.GetInt64(14)
                });
            }
            return (profiles, readings);
        }

        private readonly record struct Limits(int? Index, double? Allowance, double? Used,
            IReadOnlyDictionary<string, double>? Channels);

        private static Limits ParseExtras(string? frame, string? reading)
        {
            using var metadata = reading is null ? null : JsonDocument.Parse(reading);
            int? index = metadata is not null && metadata.RootElement.TryGetProperty("limit_index", out var value)
                && value.TryGetInt32(out var parsed) ? parsed : null;
            if (frame is null) return new(index, null, null, null);
            using var document = JsonDocument.Parse(frame);
            var root = document.RootElement;
            double? allowance = null, used = null;
            if (index is not null && root.TryGetProperty("weekly_scoped_shares", out var shares))
            {
                var matches = shares.EnumerateArray().Where(s => s.TryGetProperty("limit_index", out var i)
                    && i.ValueKind == JsonValueKind.Number && i.TryGetInt32(out var ix) && ix == index).Take(2).ToArray();
                if (matches.Length == 1)
                {
                    allowance = Number(matches[0], "allowance_percent_of_weekly");
                    used = Number(matches[0], "used_percent_of_weekly");
                }
            }
            Dictionary<string, double>? channels = null;
            if (root.TryGetProperty("seven_day_breakdown", out var breakdown)
                && breakdown.TryGetProperty("rows", out var rows))
            {
                channels = new Dictionary<string, double>(StringComparer.Ordinal);
                foreach (var channel in rows.EnumerateArray())
                    if (ClaudeQuotaSignalKeys.SafeLabel(channel.GetProperty("key").GetString()) is { } name
                        && Number(channel, "percent_of_limit") is { } points && !channels.TryAdd(name, points))
                        return new(index, allowance, used, null);
            }
            return new(index, allowance, used, channels);

            static double? Number(JsonElement element, string key) =>
                element.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number
                && v.TryGetDouble(out var n) && double.IsFinite(n) ? n : null;
        }
    }
}
