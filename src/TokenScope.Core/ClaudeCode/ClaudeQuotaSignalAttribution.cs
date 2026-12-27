using Microsoft.Data.Sqlite;

namespace TokenScope.Core.ClaudeCode;

internal sealed record ClaudeSignalSummary(string Source, string? Account, string Basis, string? Reason, int Observations);

internal sealed record ClaudeQuotaLink(string Instance, string Account, string Org, DateTimeOffset At, string Evidence);

internal sealed record ClaudeSignalResolution(string? Account, string? Org, string Basis, string? Reason, string Check)
{
    public static ClaudeSignalResolution Isolate(string reason, string? check = null) =>
        new(null, null, ClaudeQuotaAccountBases.None, reason, check ?? reason);
}

public sealed partial class ClaudeQuotaSignalStore
{
    private const string Rule = "quota-signal-association-v2";
    internal IReadOnlyList<ClaudeSignalSummary> Summary { get; private set; } = [];
    internal IReadOnlyDictionary<string, ClaudeSignalResolution> Resolutions => CapturePools().Decisions;

    private sealed record Signal(string Key, string Source, string? Instance, DateTimeOffset At, string? Account,
        string? Org, string? Session, string? Event, string? Conflict, bool Rejected, string? RawType)
    {
        public string? Plan { get; init; }
        public string? Tier { get; init; }
        public DateTimeOffset Recorded { get; init; }
        public List<SignalWindow> Windows { get; } = [];
    }
    private sealed record SignalWindow(string Scope, DateTimeOffset? Reset)
    {
        public required string Key { get; init; }
        public DateTimeOffset? ExactReset { get; init; }
        public string? Model { get; init; }
        public double? Percent { get; init; }
        public bool? Active { get; init; }
        public string? Status { get; init; }
    }
    private sealed record Interval(string Account, string Org, DateTimeOffset At, bool Conflict, bool Closed);
    private sealed record Owner(string Account, string Org, string[] Instances, DateTimeOffset From);
    private sealed record DesktopWindow(string Account, DateTimeOffset Start, DateTimeOffset End);

    // Resolve the complete observation before any account, scope, time or row limit filter.
    // No estimate or attribution is written back to a fact. New evidence can resolve a
    // previously unlinked observation; collision evidence is permanent.
    internal async Task<bool> ResolveAsync(ClaudeQuotaIdentities identities, List<ClaudeQuotaLink> links,
        HashSet<string> ambiguousInstances, HashSet<string> ambiguousOrgs,
        DateTimeOffset now, CancellationToken token, IReadOnlyDictionary<NativeLogin, NativePlan>? activeProfiles = null)
    {
        await using var read = await OpenAsync(token, readOnly: true);
        foreach (var hash in (await GetAccountLabelsAsync(token)).Keys)
            identities.Register(ClaudeIdentityKind.Account, hash);
        var desktop = await ReadIdentityEvidenceAsync(read, identities, links, token);
        var owners = await ReadOwnersAsync(read, identities, token);
        var linksChanged = await AppendLinksAsync(links, now, token);
        var timelines = await ReadIntervalsAsync(read, token);
        var signals = await ReadSignalsAsync(read, token);
        await AddSideCallsAsync(read, signals, token);
        var decisions = new Dictionary<string, ClaudeSignalResolution>(StringComparer.Ordinal);
        var refusals = new Dictionary<string, List<Signal>>();
        var lookup = new Dictionary<string, HashSet<string>>();
        foreach (var s in signals.Where(s => s.Account != null && s.Org != null))
        {
            if (!lookup.TryGetValue(s.Org!, out var accounts)) lookup[s.Org!] = accounts = [];
            accounts.Add(s.Account!);
        }
        var seenCollisions = new HashSet<string>();
        await using (var collisions = read.CreateCommand())
        {
            collisions.CommandText = "SELECT source_event_key FROM claude_observation_quarantine WHERE reason='key_collision';";
            await using var rows = await collisions.ExecuteReaderAsync(token);
            while (await rows.ReadAsync(token)) seenCollisions.Add(rows.GetString(0));
        }

        string? Issue(string? account, string? org)
        {
            var a = identities.Issue(ClaudeIdentityKind.Account, account);
            var o = identities.Issue(ClaudeIdentityKind.Organization, org);
            return a == "key_collision" || o == "key_collision" ? "key_collision" : a ?? o;
        }

        Owner? OwnerOf(Signal s) =>
            owners.GetValueOrDefault(s.Session!) is { } owner && owner.From <= s.At ? owner : null;

        // Whose clock an own channel shows, or why it shows nobody's: a config
        // file names its login, an event has the login of its instance then.
        (string Account, string Org, string? Problem) Principal(Signal s)
        {
            if (seenCollisions.Contains(s.Key)) return ("", "", "key_collision");
            if (s.Source is ClaudeQuotaSources.ClaudeConfigCache or ClaudeQuotaSources.ClaudeConfigProfile)
            {
                var issue = Issue(s.Account, s.Org);
                return (s.Account!, s.Org!, issue != "key_collision" && s.Conflict == "account_conflict" ? s.Conflict : issue);
            }
            if (identities.Issue(ClaudeIdentityKind.Event, s.Event) == "key_collision") return ("", "", "key_collision");
            if (identities.Issue(ClaudeIdentityKind.Session, s.Session) is { } sessionIssue) return ("", "", sessionIssue);
            var owner = OwnerOf(s);
            if (owner != null && Issue(owner.Account, owner.Org) is { } ownerIssue) return ("", "", ownerIssue);
            if (s.Instance is null || At(timelines, s.Instance, s.At) is not { } link) return ("", "", "unlinked_instance");
            if (link.Conflict || ambiguousInstances.Contains(s.Instance)
                || (owner != null && (owner.Account != link.Account || owner.Org != link.Org)))
                return ("", "", "account_conflict");
            return (link.Account, link.Org, Issue(link.Account, link.Org));
        }

        // The cached usage names its account itself. An event only has the last
        // login seen before it, so the login has to be the same after it too.
        bool Proves(Signal s) => s.Source == ClaudeQuotaSources.ClaudeConfigCache || OwnerOf(s) != null
            || At(timelines, s.Instance!, s.At) is { } link && Next(timelines, s.Instance!, s.At) is { Conflict: false } next
                && next.Account == link.Account && next.Org == link.Org;

        var clocks = new QuotaClocks();
        foreach (var s in OwnChannels(signals))
        {
            token.ThrowIfCancellationRequested();
            if (Principal(s) is { Problem: null } login) clocks.Observe(s, login.Account, login.Org, Proves);
        }

        ClaudeSignalResolution Resolve(Signal s)
        {
            if (s.Source is ClaudeQuotaSources.ClaudeConfigCache or ClaudeQuotaSources.ClaudeConfigProfile
                || ClaudeQuotaSignalReader.IsReferenceSource(s.Source))
            {
                var (account, org, problem) = Principal(s);
                if (problem != null) return ClaudeSignalResolution.Isolate(problem);
                var held = clocks.Held.GetValueOrDefault(s.Key);
                var check = ClaudeQuotaSignalReader.NoReference;
                foreach (var window in s.Windows)
                {
                    var result = clocks.Check(s, window, account, org);
                    if (result is ClaudeQuotaSignalReader.WeeklyPhaseConflict or ClaudeQuotaSignalReader.ConflictsWithOtherAccount)
                        return ClaudeSignalResolution.Isolate("phase_conflict", held?.Why ?? result);
                    if (result == ClaudeQuotaSignalReader.MatchesAccountSeries) check = result;
                }
                if (held is { Why: not ClaudeQuotaSignalReader.EndedByReset }) check = ClaudeQuotaSignalReader.ResetConfirmed;
                if (ClaudeQuotaSignalReader.IsReferenceSource(s.Source))
                {
                    if (s.Rejected)
                    {
                        if (!refusals.TryGetValue(s.Session!, out var events)) refusals[s.Session!] = events = [];
                        events.Add(s);
                    }
                    return new(account, org, ClaudeQuotaAccountBases.InstanceLink, null,
                        held is null ? ClaudeQuotaSignalReader.Reference : check);
                }
                if (s.Instance == "home" && s.Source == ClaudeQuotaSources.ClaudeConfigCache
                    && check != ClaudeQuotaSignalReader.MatchesAccountSeries)
                    return ClaudeSignalResolution.Isolate("unlinked_instance", check);
                return new(account, org, s.Source == ClaudeQuotaSources.ClaudeConfigCache
                    ? ClaudeQuotaAccountBases.ConfigCachedUsageAccount : ClaudeQuotaAccountBases.ConfigOauthAccount, null, check);
            }

            if (seenCollisions.Contains(s.Key)) return ClaudeSignalResolution.Isolate("key_collision");
            if (s.Source == ClaudeQuotaSources.DesktopPlanHistory)
            {
                if (identities.Issue(ClaudeIdentityKind.Organization, s.Org) is { } issue)
                    return ClaudeSignalResolution.Isolate(issue);
                var match = At(timelines, "desktop:" + s.Org, s.At);
                if (match is null || match.At != s.At || match.Conflict || ambiguousOrgs.Contains(s.Org!)
                    || lookup.GetValueOrDefault(s.Org!)?.Count > 1)
                    return ClaudeSignalResolution.Isolate("org_ambiguous");
                if (Issue(match.Account, match.Org) is { } identityIssue)
                    return ClaudeSignalResolution.Isolate(identityIssue);
                // Desktop samples have no reset. Require a corroborated active
                // interval for each quota pool before deriving an assignment.
                var pools = s.Windows.Where(w => w.Scope != ClaudeQuotaScopes.ChatWindow).ToArray();
                if (pools.Length == 0 || pools.Any(pool => !clocks.Runs(match.Account, match.Org, pool.Scope, s.At)))
                    return ClaudeSignalResolution.Isolate("phase_conflict");
                return new(match.Account, match.Org, ClaudeQuotaAccountBases.DesktopOrgMatchesConfig, null, ClaudeQuotaSignalReader.NoResets);
            }

            if (identities.Issue(ClaudeIdentityKind.Event, s.Event) == "key_collision")
                return ClaudeSignalResolution.Isolate("key_collision");
            if (identities.Issue(ClaudeIdentityKind.Session, s.Session) is { } sessionIssue)
                return ClaudeSignalResolution.Isolate(sessionIssue);
            var owner = OwnerOf(s);
            if (owner != null && Issue(owner.Account, owner.Org) is { } ownerIssue)
                return ClaudeSignalResolution.Isolate(ownerIssue);
            if (s.Source == ClaudeQuotaSources.SideCall)
            {
                if (owner is null || s.Instance is null || !owner.Instances.Contains(s.Instance))
                    return ClaudeSignalResolution.Isolate("copy_without_original");
                var active = At(timelines, s.Instance, s.At);
                if (active is null) return ClaudeSignalResolution.Isolate("unlinked_instance");
                if (active.Conflict || active.Account != owner.Account || active.Org != owner.Org
                    || ambiguousInstances.Contains(s.Instance))
                    return ClaudeSignalResolution.Isolate("account_conflict");
                return new(owner.Account, owner.Org, ClaudeQuotaAccountBases.OwnerSegment, null, "side_call_only");
            }
            // Refusal copies never inherit an account from the directory they were copied into.
            var related = (refusals.GetValueOrDefault(s.Session!) ?? [])
                .Where(e => (e.At - s.At).Duration() <= TimeSpan.FromMinutes(2)
                        && e.Windows.Any(a => s.Windows.Any(b => (a.Scope == b.Scope || (e.RawType != null && e.RawType == s.RawType))
                            && (a.Reset is null || b.Reset is null || (a.Reset.Value - b.Reset.Value).Duration() <= TimeSpan.FromSeconds(180)))))
                .Select(e => decisions[e.Key]).DistinctBy(d => (d.Account, d.Org)).ToArray();
            var covered = (desktop.GetValueOrDefault(s.Session!) ?? [])
                .Where(e => e.Start <= s.At && s.At < e.End).Select(e => e.Account).Distinct().ToArray();
            if (related.Length > 1 || covered.Length > 1
                || (owner != null && (related.Any(r => r.Account != owner.Account || r.Org != owner.Org)
                                     || covered.Any(account => account != owner.Account)))
                || (covered.Length == 1 && related.Length == 1 && covered[0] != related[0].Account))
                return ClaudeSignalResolution.Isolate("account_conflict");
            if (related.Length == 1)
                return related[0] with { Basis = ClaudeQuotaAccountBases.SameSessionRateLimitEvent, Check = "same_session_rejection" };
            if (owner != null && owner.Instances.Any(instance => !ambiguousInstances.Contains(instance)
                    && At(timelines, instance, s.At) is { Conflict: false } current
                    && current.Account == owner.Account && current.Org == owner.Org))
                return new(owner.Account, owner.Org, ClaudeQuotaAccountBases.OwnerSegment, null, "native_owner_after_start");
            if (covered.Length == 0) return ClaudeSignalResolution.Isolate("copy_without_original");
            if (identities.Issue(ClaudeIdentityKind.Account, covered[0]) is { } conflict)
                return ClaudeSignalResolution.Isolate(conflict);
            return new(covered[0], null, ClaudeQuotaAccountBases.DesktopEvidenceInterval, null, "desktop_interval");
        }

        foreach (var signal in signals)
        {
            token.ThrowIfCancellationRequested();
            decisions[signal.Key] = Resolve(signal);
        }
        var previous = Resolutions;
        var changed = decisions.Where(item => item.Value != previous.GetValueOrDefault(item.Key)).ToArray();
        if (changed.Length == 0)
        {
            return PublishNativePools(signals, decisions, clocks.Held.Values, identities, now, timelines, ambiguousInstances, activeProfiles)
                || linksChanged;
        }
        await using var write = await OpenAsync(token);
        await using var tx = write.BeginTransaction();
        // The quarantine table alone cannot say when a former gap was
        // resolved. Keep each transition, including retractions, once.
        await using var proof = write.CreateCommand();
        proof.Transaction = tx;
        proof.CommandText = """
            INSERT INTO claude_signal_decisions
                (event_key, account_key, org_key, basis, reason, series_check, rule_version, recorded_at)
            SELECT $key,$a,$o,$basis,$reason,$check,$rule,$at
            WHERE NOT EXISTS (
                SELECT 1 FROM (SELECT * FROM claude_signal_decisions
                               WHERE event_key=$key ORDER BY id DESC LIMIT 1)
                WHERE account_key IS $a AND org_key IS $o AND basis=$basis
                  AND reason IS $reason AND series_check=$check AND rule_version=$rule);
            """;
        proof.Parameters.AddWithValue("$rule", Rule);
        proof.Parameters.AddWithValue("$at", ClaudeQuotaSignalKeys.Format(now));
        foreach (var key in new[] { "$key", "$a", "$o", "$basis", "$reason", "$check" })
            proof.Parameters.Add(key, SqliteType.Text);
        await using var command = write.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            INSERT OR IGNORE INTO claude_observation_quarantine (source_event_key, reason, rule_version, at)
            VALUES ($key, $reason, $rule, $at);
            """;
        command.Parameters.AddWithValue("$rule", Rule);
        command.Parameters.AddWithValue("$at", ClaudeQuotaSignalKeys.Format(now));
        var eventKey = command.Parameters.Add("$key", SqliteType.Text);
        var reason = command.Parameters.Add("$reason", SqliteType.Text);
        foreach (var (key, decision) in changed)
        {
            Set(proof, "$key", key);
            Set(proof, "$a", decision.Account);
            Set(proof, "$o", decision.Org);
            Set(proof, "$basis", decision.Basis);
            Set(proof, "$reason", decision.Reason);
            Set(proof, "$check", decision.Check);
            await proof.ExecuteNonQueryAsync(token);
            if (decision.Reason is null) continue;
            eventKey.Value = key;
            reason.Value = decision.Reason;
            await command.ExecuteNonQueryAsync(token);
        }
        await tx.CommitAsync(token);
        Summary = signals.GroupBy(s => (s.Source, decisions[s.Key].Account, decisions[s.Key].Basis, decisions[s.Key].Reason))
            .Select(g => new ClaudeSignalSummary(g.Key.Source, g.Key.Account, g.Key.Basis, g.Key.Reason, g.Count()))
            .OrderBy(s => s.Source).ThenBy(s => s.Account).ThenBy(s => s.Reason).ToArray();
        PublishNativePools(signals, decisions, clocks.Held.Values, identities, now, timelines, ambiguousInstances, activeProfiles);
        return true;
    }

    // The query returns the events first and then the files, both in the order
    // of observation. The default directory is nobody's own channel.
    private static IEnumerable<Signal> OwnChannels(List<Signal> signals)
    {
        var events = signals.FindIndex(s => !ClaudeQuotaSignalReader.IsReferenceSource(s.Source));
        if (events < 0) events = signals.Count;
        var file = events;
        for (var e = 0; ;)
        {
            while (file < signals.Count && (signals[file].Source != ClaudeQuotaSources.ClaudeConfigCache
                || signals[file].Instance == "home")) file++;
            if (e < events && (file == signals.Count || signals[e].At <= signals[file].At)) yield return signals[e++];
            else if (file < signals.Count) yield return signals[file++];
            else yield break;
        }
    }

    private static Interval? At(Dictionary<string, List<Interval>> timelines, string instance, DateTimeOffset at)
    {
        if (!timelines.TryGetValue(instance, out var anchors) || Until(anchors, at) is not (> 0 and var count)) return null;
        var edge = anchors[count - 1];
        return edge.Closed && at > edge.At ? null : edge;
    }

    /// <summary>The first login seen at that time or after it.</summary>
    private static Interval? Next(Dictionary<string, List<Interval>> timelines, string instance, DateTimeOffset at)
    {
        if (!timelines.TryGetValue(instance, out var anchors)) return null;
        var count = Until(anchors, at);
        if (count > 0 && anchors[count - 1].At == at) return anchors[count - 1];
        return count < anchors.Count ? anchors[count] : null;
    }

    private static int Until(List<Interval> anchors, DateTimeOffset at)
    {
        var lo = 0;
        var hi = anchors.Count;
        while (lo < hi)
        {
            var mid = lo + (hi - lo) / 2;
            if (anchors[mid].At > at) hi = mid;
            else lo = mid + 1;
        }
        return lo;
    }

    private async Task<bool> AppendLinksAsync(List<ClaudeQuotaLink> links, DateTimeOffset now, CancellationToken token)
    {
        if (links.Count == 0) return false;
        // The login that made a link may be gone by the next pass.
        await using var connection = await OpenAsync(token, durable: true);
        await using var tx = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            INSERT OR IGNORE INTO claude_instance_account_links
                (instance, account_key, org_key, action, at, evidence, rule_version, recorded_at)
            VALUES ($instance, $account, $org, 'open', $at, $evidence, $rule, $now);
            """;
        command.Parameters.AddWithValue("$rule", Rule);
        command.Parameters.AddWithValue("$now", ClaudeQuotaSignalKeys.Format(now));
        foreach (var p in new[] { "$instance", "$account", "$org", "$at", "$evidence" })
            command.Parameters.Add(p, SqliteType.Text);
        var changed = false;
        foreach (var link in links)
        {
            Set(command, "$instance", link.Instance);
            Set(command, "$account", link.Account);
            Set(command, "$org", link.Org);
            Set(command, "$at", ClaudeQuotaSignalKeys.Format(link.At));
            Set(command, "$evidence", link.Evidence);
            changed |= await command.ExecuteNonQueryAsync(token) != 0;
        }
        if (changed)
        {
            // Keep the last agreeing instant, not the whole interval up to a new login.
            command.CommandText = """
                INSERT OR IGNORE INTO claude_instance_account_links
                    (instance, account_key, org_key, action, at, evidence, rule_version, recorded_at)
                SELECT a.instance, a.account_key, a.org_key, 'close', a.at, a.evidence, $rule, $now
                FROM claude_instance_account_links a
                JOIN claude_instance_intervals i ON i.instance=a.instance AND i.at=a.at
                JOIN claude_instance_intervals n ON n.instance=i.instance AND n.at=i.next_at
                WHERE a.action='open' AND i.identities=1 AND
                    (n.identities<>1 OR n.account_key<>a.account_key OR n.org_key<>a.org_key);
                """;
            await command.ExecuteNonQueryAsync(token);
        }
        await tx.CommitAsync(token);
        if (changed) _revisions?.Advance(Hosting.SnapshotSource.Claude);
        return changed;
    }

    private static async Task<Dictionary<string, List<Interval>>> ReadIntervalsAsync(SqliteConnection connection, CancellationToken token)
    {
        var result = new Dictionary<string, List<Interval>>();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT instance,account_key,org_key,at,identities,closed FROM claude_instance_intervals ORDER BY instance,at;";
        await using var rows = await command.ExecuteReaderAsync(token);
        while (await rows.ReadAsync(token))
        {
            var instance = rows.GetString(0);
            if (!result.TryGetValue(instance, out var anchors)) result[instance] = anchors = [];
            anchors.Add(new(rows.GetString(1), rows.GetString(2), ClaudeQuotaSignalKeys.ParseTime(rows.GetString(3)),
                rows.GetInt32(4) != 1, rows.GetBoolean(5)));
        }
        return result;
    }

    private static async Task<List<Signal>> ReadSignalsAsync(SqliteConnection connection, CancellationToken token)
    {
        var signals = new List<Signal>();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT o.observation_key,o.source,o.instance,o.observed_at,o.account_hash,o.org_hash,o.session_key,
                   o.source_record_id,o.account_check,o.event_status,r.limit_scope,r.resets_at,o.event_limit_type,
                   r.window_key,r.scope_model,r.used_percent,r.is_active,r.window_status,
                   o.plan_type,o.rate_limit_tier,r.resets_at_raw,o.ingested_at
            FROM cc_quota_observations o LEFT JOIN cc_quota_readings r USING(observation_key)
            ORDER BY CASE WHEN o.source IN ('t3_provider_log','t3_seed_csv') THEN 0 ELSE 1 END,
                     o.observed_at,o.observation_key;
            """;
        await using var rows = await command.ExecuteReaderAsync(token);
        while (await rows.ReadAsync(token))
        {
            if (signals.Count == 0 || signals[^1].Key != rows.GetString(0))
                signals.Add(new(rows.GetString(0), rows.GetString(1), NullableString(rows, 2),
                    ClaudeQuotaSignalKeys.ParseTime(rows.GetString(3)), NullableString(rows, 4),
                    NullableString(rows, 5), NullableString(rows, 6), NullableString(rows, 7),
                    NullableString(rows, 8), NullableString(rows, 9) == "rejected", NullableString(rows, 12))
                {
                    Plan = NullableString(rows, 18),
                    Tier = NullableString(rows, 19),
                    Recorded = rows.GetString(1) == ClaudeQuotaSources.ClaudeConfigProfile
                        ? ClaudeQuotaSignalKeys.ParseTime(rows.GetString(21)) : default
                });
            if (!rows.IsDBNull(10))
                signals[^1].Windows.Add(new SignalWindow(rows.GetString(10),
                    rows.IsDBNull(11) ? null : ClaudeQuotaSignalKeys.ParseTime(rows.GetString(11)))
                {
                    Key = rows.GetString(13),
                    ExactReset = ClaudeQuotaSignalKeys.ParseResets(NullableString(rows, 20)),
                    Model = NullableString(rows, 14),
                    Percent = rows.IsDBNull(15) ? null : rows.GetDouble(15),
                    Active = rows.IsDBNull(16) ? null : rows.GetBoolean(16),
                    Status = NullableString(rows, 17)
                });
        }
        return signals;
    }

    // Side calls stay in their native table. Only their time, session and root
    // label enter the attribution check; they never become quota observations.
    private static async Task AddSideCallsAsync(SqliteConnection connection, List<Signal> signals, CancellationToken token)
    {
        if (!await TableExistsAsync(connection, "cc_side_calls", token)) return;
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT call_key, session_key, root_kind, observed_at FROM cc_side_calls;";
        await using var rows = await command.ExecuteReaderAsync(token);
        while (await rows.ReadAsync(token))
        {
            var root = rows.GetString(2);
            signals.Add(new(rows.GetString(0), ClaudeQuotaSources.SideCall,
                root.StartsWith("t3:", StringComparison.Ordinal) ? root[3..] : null,
                ClaudeQuotaSignalKeys.ParseTime(rows.GetString(3)), null, null, rows.GetString(1), null, null, false, null));
        }
    }

    // Require a single native principal, an actual segment start (never
    // backdate the first owner), and an independent, matching WS-C mapping.
    private static async Task<Dictionary<string, Owner>> ReadOwnersAsync(
        SqliteConnection connection, ClaudeQuotaIdentities identities, CancellationToken token)
    {
        var owners = new Dictionary<string, Owner>();
        if (!await TableExistsAsync(connection, "cc_owner_segments", token)) return owners;
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT s.session_id, MIN(s.owner_account), MIN(s.owner_organization), MIN(r.instance_ids), MIN(s.starts_at)
            FROM cc_owner_segments s LEFT JOIN cc_instance_roots r USING(root_path)
            WHERE s.session_id IS NOT NULL
            GROUP BY s.session_id
            HAVING COUNT(DISTINCT s.owner_account)=1 AND COUNT(DISTINCT s.owner_organization)=1
                AND COUNT(DISTINCT s.root_path)=1 AND COUNT(r.root_path)=COUNT(*)
                AND MIN(s.starts_at) IS NOT NULL AND MIN(r.mapping_state)='sole-principal'
                AND MIN(s.owner_account)=MIN(r.mapped_account)
                AND MIN(s.owner_organization)=MIN(r.identity_organization);
            """;
        await using var rows = await command.ExecuteReaderAsync(token);
        while (await rows.ReadAsync(token))
        {
            if (identities.Session(NullableString(rows, 0)) is not { } session
                || identities.Reference(ClaudeIdentityKind.Account, NullableString(rows, 1)) is not { } account
                || identities.Reference(ClaudeIdentityKind.Organization, NullableString(rows, 2)) is not { } org) continue;
            owners[session] = new(account, org, (NullableString(rows, 3) ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries),
                ClaudeQuotaSignalKeys.ParseTime(rows.GetString(4)));
        }
        return owners;
    }

    private static async Task<Dictionary<string, List<DesktopWindow>>> ReadIdentityEvidenceAsync(
        SqliteConnection connection, ClaudeQuotaIdentities identities, List<ClaudeQuotaLink> links, CancellationToken token)
    {
        var desktop = new Dictionary<string, List<DesktopWindow>>();
        if (await TableExistsAsync(connection, "cc_sessions", token))
        {
            await using var sessions = connection.CreateCommand();
            sessions.CommandText = "SELECT session_id FROM cc_sessions;";
            await using var rows = await sessions.ExecuteReaderAsync(token);
            while (await rows.ReadAsync(token)) identities.Session(NullableString(rows, 0));
        }
        if (await TableExistsAsync(connection, "cc_desktop_message_accounts", token))
        {
            await using var keys = connection.CreateCommand();
            keys.CommandText = "SELECT DISTINCT account_key FROM cc_desktop_message_accounts;";
            await using var rows = await keys.ExecuteReaderAsync(token);
            while (await rows.ReadAsync(token)) identities.Register(ClaudeIdentityKind.Account, NullableString(rows, 0));
        }
        if (await TableExistsAsync(connection, "cc_desktop_account_evidence", token)
            && await TableExistsAsync(connection, "cc_limit_events", token))
        {
            await using var intervals = connection.CreateCommand();
            intervals.CommandText = """
                SELECT DISTINCT m.session_id, e.account_key, e.starts_at, e.ends_at
                FROM cc_desktop_account_evidence e JOIN cc_messages m USING(message_key)
                WHERE m.session_id IN (SELECT session_id FROM cc_limit_events);
                """;
            await using var rows = await intervals.ExecuteReaderAsync(token);
            while (await rows.ReadAsync(token))
            {
                if (identities.Session(NullableString(rows, 0)) is not { } session
                    || identities.Register(ClaudeIdentityKind.Account, NullableString(rows, 1)) is not { } account
                    || rows.IsDBNull(2) || rows.IsDBNull(3)) continue;
                if (!desktop.TryGetValue(session, out var windows)) desktop[session] = windows = [];
                windows.Add(new(account, ClaudeQuotaSignalKeys.ParseTime(rows.GetString(2)), ClaudeQuotaSignalKeys.ParseTime(rows.GetString(3))));
            }
        }
        // WS-C proves the starting instant only for single-principal isolated
        // directories. Never infer a historical login from today's config.
        if (await TableExistsAsync(connection, "cc_instance_roots", token))
        {
            await using var roots = connection.CreateCommand();
            roots.CommandText = """
                SELECT instance_ids,mapped_account,identity_organization,mapped_since
                FROM cc_instance_roots WHERE mapping_state='sole-principal' AND mapped_since IS NOT NULL;
                """;
            await using var rows = await roots.ExecuteReaderAsync(token);
            while (await rows.ReadAsync(token))
            {
                if (identities.Reference(ClaudeIdentityKind.Account, NullableString(rows, 1)) is not { } account
                    || identities.Reference(ClaudeIdentityKind.Organization, NullableString(rows, 2)) is not { } org) continue;
                foreach (var id in (NullableString(rows, 0) ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries))
                    if (ClaudeQuotaSignalKeys.SafeLabel(id) is { } instance)
                        links.Add(new(instance, account, org, ClaudeQuotaSignalKeys.ParseTime(rows.GetString(3)), "session_owner"));
            }
        }
        return desktop;
    }
}
