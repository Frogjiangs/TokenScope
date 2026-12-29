using Microsoft.Data.Sqlite;
using TokenScope.Core.ClaudeCode.Forecast;

namespace TokenScope.Core.ClaudeCode;

public sealed partial class ClaudeQuotaSignalStore
{
    private sealed partial class NativeRead
    {
        private sealed record OwnerProof(string Key, string Account, string Org, string Instance,
            string Evidence, DateTimeOffset RecordedAt, DateTimeOffset VisibleAt);

        /// <param name="Charges">The key of the charge, by the number of the response.</param>
        /// <param name="Main">By conversation: its main responses in the order of time, each as it was stored last.</param>
        /// <param name="Messages">Optional unified per-charge metadata (short session hash, web searches, first-seen receipt) built in the same observation pass.</param>
        internal sealed record Meter(List<ClaudeUsageFact> Calls, List<ClaudeDecisionFact> Decisions,
            Dictionary<long, string> Charges, Dictionary<string, List<ClaudeUsageFact>> Main)
        {
            public Dictionary<string, TokenScope.Core.Forecast.Adapters.ClaudeMessageInfo>? Messages { get; init; }
        }

        private readonly record struct SegmentRow(
            long RowId,
            string? RootPath,
            string? SessionId,
            string OwnerAccount,
            string? OwnerOrganization,
            string StartsAtRaw,
            long Seq,
            DateTimeOffset RecordedAt);

        private readonly record struct RawOwnerSourceRow(
            long MessageRowId,
            string ObservedAtRaw,
            string SourcePath,
            string? ParentPath,
            long OwnerSeq,
            string? OwnerAccount,
            string? OwnerOrganization,
            string? SessionId,
            DateTimeOffset FirstSeenAt);

        private sealed record OwnerLookupData(
            Dictionary<string, (DateTimeOffset FirstSeen, string Instance)> Roots,
            Dictionary<(string Path, long Seq), SegmentRow> DirectSegments,
            Dictionary<string, List<SegmentRow>> SegmentsByPath,
            List<RawOwnerSourceRow> Sources);

        private readonly record struct RawObservationRow(
            long MessageRowId,
            DateTimeOffset ObservedAt,
            string Model,
            string? Speed,
            bool IsSidechain,
            string SessionId,
            long InputTokens,
            long OutputTokens,
            long CacheWrite5mTokens,
            long CacheWrite1hTokens,
            long CacheReadTokens,
            string FirstSeenRaw,
            DateTimeOffset FirstSeenAt,
            bool Legacy,
            long ObsRowId,
            long WebSearches);

        private readonly record struct DecisionData(
            Dictionary<long, ClaudeDecisionFact> Receipts,
            Dictionary<long, string> Charges,
            List<ClaudeDecisionFact> Decisions);

        internal async Task<(List<ClaudeUsageFact>, List<ClaudeDecisionFact>, List<ClaudeSideFact>)> MeterAsync(
            bool live, CancellationToken token)
        {
            var meter = await ResponsesAsync(token);
            var side = await SideAsync(live, token);
            return (meter.Calls, meter.Decisions, side.ConvertAll(call => Estimated(call.Fact, meter.Main.GetValueOrDefault(call.Session))));
        }

        internal async Task<Meter> ResponsesAsync(CancellationToken token, bool includeMessages = false)
        {
            var decisionData = await ReadDecisionsAsync(token);
            var owners = only is null
                ? ResolveOwnerProofs(await ReadOwnerLookupDataAsync(token), decisionData.Receipts)
                : await ReadOwnerProofsFilteredAsync(decisionData.Receipts, token);
            var rawObs = await ReadRawObservationsAsync(token);
            return FinalizeResponses(decisionData, owners, rawObs, includeMessages);
        }

        internal async Task<Meter> ResponsesParallelAsync(
            NativeRead ownersReader,
            NativeRead observationsReader,
            bool includeMessages,
            CancellationToken token)
        {
            var decisionsTask = Task.Run(() => ReadDecisionsAsync(token), token);
            var ownersTask = Task.Run(() => ownersReader.ReadOwnerLookupDataAsync(token), token);
            var obsTask = Task.Run(() => observationsReader.ReadRawObservationsAsync(token), token);
            await Task.WhenAll(decisionsTask, ownersTask, obsTask);
            var decisionData = await decisionsTask;
            var owners = ResolveOwnerProofs(await ownersTask, decisionData.Receipts);
            return FinalizeResponses(decisionData, owners, await obsTask, includeMessages);
        }

        private async Task<DecisionData> ReadDecisionsAsync(CancellationToken token)
        {
            var receipts = new Dictionary<long, ClaudeDecisionFact>();
            var charges = new Dictionary<long, string>();
            var decisions = new List<ClaudeDecisionFact>();
            await using var command = Query($"""
                SELECT m.rowid,m.message_key,d.decision_id,d.account,d.evidence,d.rules,d.decided_at
                FROM cc_messages m LEFT JOIN cc_attribution_decisions d
                  ON d.message_key=m.message_key AND d.decided_at <= $k
                WHERE {_period}
                  AND {TokenScope.Core.Analytics.DeepSeekUsage.ClaudeOnly("m.model")};
                """);
            await using var row = await command.ExecuteReaderAsync(token);
            while (await row.ReadAsync(token))
            {
                var id = row.GetInt64(0);
                if (!charges.TryGetValue(id, out var key))
                {
                    key = ClaudeQuotaSignalKeys.Digest("claude-charge:" + row.GetString(1));
                    charges[id] = key;
                }
                if (row.IsDBNull(2)) continue;
                var recordedAt = Time(row, 6);
                var decision = new ClaudeDecisionFact(key, row.GetInt64(2),
                    identities.Resolve(ClaudeIdentityKind.Account, NullableString(row, 3)),
                    row.GetString(4), row.GetString(5), recordedAt, recordedAt);
                decisions.Add(decision);
                if (!receipts.TryGetValue(id, out var prior) || prior.Revision < decision.Revision)
                    receipts[id] = decision;
            }
            return new(receipts, charges, decisions);
        }

        private async Task<List<RawObservationRow>> ReadRawObservationsAsync(CancellationToken token)
        {
            var rows = new List<RawObservationRow>();
            // Only rows actually accepted by the native ledger can revise a
            // charge. Before the flag, a retained original and the tuple still
            // in the ledger are witnesses. Unrelated copies are not revisions.
            await using var command = Query($"""
                SELECT m.rowid,m.observed_at,m.model,m.speed,m.is_sidechain,m.session_id,
                       o.input_tokens,o.output_tokens,o.cache_write_5m_tokens,o.cache_write_1h_tokens,
                       o.cache_read_tokens,o.first_seen_at,o.accepted,o.rowid,o.web_search_requests
                FROM cc_messages m JOIN cc_message_observations o USING(message_key)
                WHERE {_period} AND o.first_seen_at <= $k AND
                      {TokenScope.Core.Analytics.DeepSeekUsage.ClaudeOnly("m.model")} AND
                      (o.accepted=1 OR (o.accepted IS NULL AND (
                        o.origin='stored-before-provenance' OR
                        (o.source_path=m.source_path AND o.rowid=(
                          SELECT MIN(x.rowid) FROM cc_message_observations x
                          WHERE x.message_key=m.message_key AND x.source_path=m.source_path)) OR (
                        o.input_tokens=m.input_tokens AND o.output_tokens=m.output_tokens AND
                        o.cache_write_5m_tokens=m.cache_write_5m_tokens AND
                        o.cache_write_1h_tokens=m.cache_write_1h_tokens AND
                        o.cache_read_tokens=m.cache_read_tokens AND o.web_search_requests=m.web_search_requests))))
                ORDER BY m.observed_at,m.rowid,o.first_seen_at,o.rowid;
                """);
            await using var row = await command.ExecuteReaderAsync(token);
            while (await row.ReadAsync(token))
            {
                var firstSeenRaw = row.GetString(11);
                rows.Add(new RawObservationRow(
                    row.GetInt64(0),
                    Time(row, 1),
                    row.GetString(2),
                    NullableString(row, 3),
                    row.GetBoolean(4),
                    row.GetString(5),
                    row.GetInt64(6),
                    row.GetInt64(7),
                    row.GetInt64(8),
                    row.GetInt64(9),
                    row.GetInt64(10),
                    firstSeenRaw,
                    ClaudeQuotaSignalKeys.ParseTime(firstSeenRaw),
                    row.IsDBNull(12),
                    row.GetInt64(13),
                    row.GetInt64(14)));
            }
            return rows;
        }

        private static Meter FinalizeResponses(
            DecisionData decisionData,
            Dictionary<long, OwnerProof?> owners,
            List<RawObservationRow> rawObs,
            bool includeMessages)
        {
            var calls = new List<ClaudeUsageFact>(rawObs.Count);
            var main = new Dictionary<string, List<ClaudeUsageFact>>(StringComparer.Ordinal);
            var sessions = new Dictionary<string, string?>(StringComparer.Ordinal);
            var messages = includeMessages
                ? new Dictionary<string, TokenScope.Core.Forecast.Adapters.ClaudeMessageInfo>(StringComparer.Ordinal)
                : null;
            var msgWinner = includeMessages
                ? new Dictionary<long, (bool Accepted, string FirstSeenRaw, long ObsRowId)>()
                : null;

            long? last = null;
            for (int i = 0; i < rawObs.Count; i++)
            {
                var r = rawObs[i];
                var id = r.MessageRowId;
                var chargeKey = decisionData.Charges[id];

                if (includeMessages)
                {
                    if (!sessions.TryGetValue(r.SessionId, out var shortKeyForMsg))
                        sessions[r.SessionId] = shortKeyForMsg = ClaudeQuotaSignalKeys.ShortHash(r.SessionId);
                    if (shortKeyForMsg is not null)
                    {
                        bool accepted = !r.Legacy;
                        bool replace = !msgWinner!.TryGetValue(id, out var prev);
                        if (!replace)
                        {
                            // Exact parity with SQL:
                            // ORDER BY CASE WHEN a.accepted=1 THEN a.rowid END DESC, a.first_seen_at DESC, a.rowid DESC
                            if (accepted != prev.Accepted)
                                replace = accepted;
                            else if (accepted)
                                replace = r.ObsRowId > prev.ObsRowId;
                            else
                            {
                                int cmp = string.CompareOrdinal(r.FirstSeenRaw, prev.FirstSeenRaw);
                                replace = cmp > 0 || (cmp == 0 && r.ObsRowId > prev.ObsRowId);
                            }
                        }
                        if (replace)
                        {
                            msgWinner[id] = (accepted, r.FirstSeenRaw, r.ObsRowId);
                            messages![chargeKey] = new TokenScope.Core.Forecast.Adapters.ClaudeMessageInfo(
                                shortKeyForMsg, r.WebSearches, r.FirstSeenAt);
                        }
                    }
                }

                var parts = new ClaudeTokenParts(r.InputTokens, r.OutputTokens, r.CacheWrite5mTokens,
                    r.CacheWrite1hTokens, r.CacheReadTokens);
                if (r.Legacy && last == id && calls[^1].Parts == parts) continue;
                var owner = owners.GetValueOrDefault(id);
                var call = new ClaudeUsageFact(chargeKey, r.ObservedAt, r.FirstSeenAt,
                    ClaudeModelPricing.NormalizeModel(r.Model),
                    r.Speed?.ToLowerInvariant() ?? "unknown",
                    parts, r.IsSidechain)
                {
                    ChargeRevision = r.Legacy ? null : r.ObsRowId,
                    AccountKey = decisionData.Receipts.GetValueOrDefault(id)?.AccountKey,
                    OrgKey = owner?.Org, Instance = owner?.Instance,
                    OwnerKey = owner?.Key, OwnerRecordedAt = owner?.RecordedAt,
                    ProofVisibleAt = owner?.VisibleAt
                    // Speed and a session-level overage event prove neither
                    // this response's payment route nor its settlement clock.
                };
                calls.Add(call);
                if (!call.Subagent)
                {
                    if (!sessions.TryGetValue(r.SessionId, out var shortKey))
                        sessions[r.SessionId] = shortKey = ClaudeQuotaSignalKeys.ShortHash(r.SessionId);
                    if (!main.TryGetValue(shortKey!, out var list)) main[shortKey!] = list = [];
                    if (last == id) list[^1] = call;
                    else list.Add(call);
                }
                last = id;
            }
            return new(calls, decisionData.Decisions, decisionData.Charges, main) { Messages = messages };
        }

        private async Task<OwnerLookupData> ReadOwnerLookupDataAsync(CancellationToken token)
        {
            var roots = new Dictionary<string, (DateTimeOffset FirstSeen, string Instance)>(StringComparer.Ordinal);
            await using (var cmd = Query("SELECT root_path, first_seen_at, instance_ids FROM cc_instance_roots WHERE first_seen_at <= $k;"))
            await using (var row = await cmd.ExecuteReaderAsync(token))
            {
                while (await row.ReadAsync(token))
                {
                    if (Instance(NullableString(row, 2)) is { } instance)
                        roots[row.GetString(0)] = (Time(row, 1), instance);
                }
            }

            var directSegments = new Dictionary<(string Path, long Seq), SegmentRow>();
            var segmentsByPath = new Dictionary<string, List<SegmentRow>>(StringComparer.Ordinal);
            await using (var cmd = Query("""
                SELECT rowid, path, seq, root_path, session_id, owner_account, owner_organization, starts_at, recorded_at
                FROM cc_owner_segments
                WHERE recorded_at <= $k AND starts_at IS NOT NULL;
                """))
            await using (var row = await cmd.ExecuteReaderAsync(token))
            {
                while (await row.ReadAsync(token))
                {
                    var path = row.GetString(1);
                    var seq = row.GetInt64(2);
                    var seg = new SegmentRow(
                        row.GetInt64(0),
                        NullableString(row, 3),
                        NullableString(row, 4),
                        row.GetString(5),
                        NullableString(row, 6),
                        row.GetString(7),
                        seq,
                        Time(row, 8));
                    directSegments[(path, seq)] = seg;
                    if (!segmentsByPath.TryGetValue(path, out var list))
                        segmentsByPath[path] = list = [];
                    list.Add(seg);
                }
            }
            foreach (var list in segmentsByPath.Values)
            {
                if (list.Count > 1)
                {
                    list.Sort(static (a, b) =>
                    {
                        int cmp = string.CompareOrdinal(a.StartsAtRaw, b.StartsAtRaw);
                        return cmp != 0 ? cmp : a.Seq.CompareTo(b.Seq);
                    });
                }
            }

            var sources = new List<RawOwnerSourceRow>();
            await using (var cmd = Query($"""
                SELECT m.rowid, m.observed_at, s.source_path, s.parent_path, s.owner_seq,
                       s.owner_account, s.owner_organization, s.session_id, s.first_seen_at
                FROM cc_messages m
                JOIN cc_message_sources s USING(message_key)
                WHERE {_period} AND s.first_seen_at <= $k AND s.owner_conflict = 0 AND s.owner_rejected = 0
                  AND {TokenScope.Core.Analytics.DeepSeekUsage.ClaudeOnly("m.model")};
                """))
            await using (var row = await cmd.ExecuteReaderAsync(token))
            {
                while (await row.ReadAsync(token))
                {
                    sources.Add(new RawOwnerSourceRow(
                        row.GetInt64(0),
                        row.GetString(1),
                        row.GetString(2),
                        NullableString(row, 3),
                        row.GetInt64(4),
                        NullableString(row, 5),
                        NullableString(row, 6),
                        NullableString(row, 7),
                        Time(row, 8)));
                }
            }

            return new OwnerLookupData(roots, directSegments, segmentsByPath, sources);
        }

        private Dictionary<long, OwnerProof?> ResolveOwnerProofs(
            OwnerLookupData data,
            IReadOnlyDictionary<long, ClaudeDecisionFact> receipts)
        {
            var result = new Dictionary<long, OwnerProof?>();
            for (int i = 0; i < data.Sources.Count; i++)
            {
                var s = data.Sources[i];
                var id = s.MessageRowId;
                var basis = s.OwnerAccount is null
                    ? ClaudeCodeStore.EvidenceSessionOwnerParent
                    : ClaudeCodeStore.EvidenceSessionOwner;
                if (!receipts.TryGetValue(id, out var d) || d.AccountKey is null || d.Evidence != basis)
                    continue;

                SegmentRow seg;
                if (s.OwnerAccount is not null)
                {
                    if (!data.DirectSegments.TryGetValue((s.SourcePath, s.OwnerSeq), out seg))
                        continue;
                    if (!string.Equals(seg.OwnerAccount, s.OwnerAccount, StringComparison.Ordinal)
                        || seg.OwnerOrganization is null
                        || s.OwnerOrganization is null
                        || !string.Equals(seg.OwnerOrganization, s.OwnerOrganization, StringComparison.Ordinal)
                        || string.CompareOrdinal(seg.StartsAtRaw, s.ObservedAtRaw) > 0)
                        continue;
                    // Exact inline equivalent of NOT EXISTS (cc_replayed_sources) under owner_conflict=0 AND owner_rejected=0
                    // on PK (message_key, source_path): only cc_cross_session_copies can match when owner_account IS NOT NULL.
                    if (!string.IsNullOrEmpty(s.SessionId) && !string.IsNullOrEmpty(seg.SessionId)
                        && !string.Equals(s.SessionId, seg.SessionId, StringComparison.OrdinalIgnoreCase))
                        continue;
                }
                else
                {
                    if (s.ParentPath is null || !data.SegmentsByPath.TryGetValue(s.ParentPath, out var list))
                        continue;
                    int lo = 0, hi = list.Count;
                    while (lo < hi)
                    {
                        int mid = lo + ((hi - lo) >> 1);
                        if (string.CompareOrdinal(list[mid].StartsAtRaw, s.ObservedAtRaw) <= 0)
                            lo = mid + 1;
                        else
                            hi = mid;
                    }
                    int idx = lo - 1;
                    if (idx < 0) continue;
                    seg = list[idx];
                }

                if (seg.RootPath is null || !data.Roots.TryGetValue(seg.RootPath, out var root))
                    continue;
                if (identities.Resolve(ClaudeIdentityKind.Account, seg.OwnerAccount) != d.AccountKey
                    || identities.Resolve(ClaudeIdentityKind.Organization, seg.OwnerOrganization) is not { } org)
                    continue;

                var proof = new OwnerProof("owner-" + seg.RowId, d.AccountKey, org, root.Instance, basis,
                    seg.RecordedAt, Max(seg.RecordedAt, Max(s.FirstSeenAt, root.FirstSeen)));
                if (result.TryGetValue(id, out var previous))
                {
                    if (previous is null) continue;
                    if (previous.Org != org || previous.Instance != root.Instance)
                    {
                        result[id] = null;
                        continue;
                    }
                    if (previous.VisibleAt <= proof.VisibleAt) continue;
                }
                result[id] = proof;
            }
            return result;
        }

        private async Task<Dictionary<long, OwnerProof?>> ReadOwnerProofsFilteredAsync(
            IReadOnlyDictionary<long, ClaudeDecisionFact> receipts, CancellationToken token)
        {
            // Filtered incremental path (only is not null): avoids scanning all segments,
            // while still replacing the redundant cc_replayed_sources view subquery with the
            // exact inline cross-session copy check (owner_conflict=0 AND owner_rejected=0 guarantees
            // the second branch of cc_replayed_sources can never match PK (message_key, source_path)).
            await using var command = Query($"""
                SELECT m.rowid,o.rowid,o.owner_account,o.owner_organization,o.recorded_at,s.first_seen_at,
                       r.first_seen_at,r.instance_ids,s.owner_account IS NULL
                FROM cc_message_sources s
                JOIN cc_messages m USING(message_key)
                JOIN cc_owner_segments o ON o.rowid=CASE WHEN s.owner_account IS NOT NULL
                    THEN (SELECT a.rowid FROM cc_owner_segments a
                          WHERE a.path=s.source_path AND a.seq=s.owner_seq AND a.owner_account=s.owner_account
                          AND a.owner_organization=s.owner_organization)
                    ELSE (SELECT a.rowid FROM cc_owner_segments a
                          WHERE a.path=s.parent_path AND a.starts_at<=m.observed_at AND a.recorded_at<=$k
                          ORDER BY a.starts_at DESC,a.seq DESC LIMIT 1) END
                JOIN cc_instance_roots r ON r.root_path=o.root_path
                WHERE {_period} AND s.first_seen_at<=$k AND s.owner_conflict=0 AND s.owner_rejected=0
                  AND {TokenScope.Core.Analytics.DeepSeekUsage.ClaudeOnly("m.model")}
                  AND NOT COALESCE(s.owner_account IS NOT NULL
                           AND NULLIF(s.session_id, '') <> NULLIF(o.session_id, '') COLLATE NOCASE, 0)
                  AND o.starts_at<=m.observed_at AND o.recorded_at<=$k AND r.first_seen_at<=$k;
                """);
            var result = new Dictionary<long, OwnerProof?>();
            await using var row = await command.ExecuteReaderAsync(token);
            while (await row.ReadAsync(token))
            {
                var id = row.GetInt64(0);
                var basis = row.GetBoolean(8) ? ClaudeCodeStore.EvidenceSessionOwnerParent
                    : ClaudeCodeStore.EvidenceSessionOwner;
                if (!receipts.TryGetValue(id, out var d) || d.AccountKey is null || d.Evidence != basis
                    || identities.Resolve(ClaudeIdentityKind.Account, NullableString(row, 2)) != d.AccountKey
                    || identities.Resolve(ClaudeIdentityKind.Organization, NullableString(row, 3)) is not { } org
                    || Instance(NullableString(row, 7)) is not { } instance) continue;
                var recordedAt = Time(row, 4);
                var proof = new OwnerProof("owner-" + row.GetInt64(1), d.AccountKey, org, instance, basis,
                    recordedAt, Max(recordedAt, Max(Time(row, 5), Time(row, 6))));
                if (result.TryGetValue(id, out var previous))
                {
                    if (previous is null) continue;
                    if (previous.Org != org || previous.Instance != instance)
                    {
                        result[id] = null;
                        continue;
                    }
                    if (previous.VisibleAt <= proof.VisibleAt) continue;
                }
                result[id] = proof;
            }
            return result;
        }

        /// <summary>
        /// What <see cref="ReadOwnerProofsAsync"/> goes by, for each file a response is in: when that was recorded, and the
        /// file whose segments as they are now decide who the owner is. That is the parent of a child without an owner of
        /// its own, and the file itself as long as the segment has not begun.
        /// </summary>
        internal async Task<List<(long Number, string Recorded, string? Path)>> OwnerSourcesAsync(CancellationToken token)
        {
            await using var command = Query($"""
                SELECT m.rowid, MAX(s.first_seen_at, IFNULL(a.recorded_at, '')),
                       CASE WHEN s.owner_account IS NULL THEN s.parent_path WHEN a.starts_at IS NULL THEN s.source_path END
                FROM cc_messages m JOIN cc_message_sources s USING(message_key)
                LEFT JOIN cc_owner_segments a ON s.owner_account IS NOT NULL AND a.path=s.source_path AND a.seq=s.owner_seq
                WHERE {_period} AND s.owner_conflict=0 AND s.owner_rejected=0;
                """);
            var result = new List<(long, string, string?)>();
            await using var row = await command.ExecuteReaderAsync(token);
            while (await row.ReadAsync(token)) result.Add((row.GetInt64(0), row.GetString(1), NullableString(row, 2)));
            return result;
        }

        /// <summary>A keep-warm call reads what the conversation had sent with its previous main response.</summary>
        internal static ClaudeSideFact Estimated(ClaudeSideFact call, List<ClaudeUsageFact>? main) =>
            call is { AccountKey: not null, OrgKey: not null, Kind: "keep-warm" }
                && main?.LastOrDefault(x => x.At <= call.At) is { } previous
                && previous.AccountKey == call.AccountKey && previous.OrgKey == call.OrgKey
                ? call with { EstimatedUsd = ClaudeModelPricing.Estimate(call.Model, 0, 0, 0, 0, previous.Parts.Total - previous.Parts.Output) }
                : call;

        /// <summary>Without what a call cost: see <see cref="Estimated"/>.</summary>
        internal async Task<List<(ClaudeSideFact Fact, string Session)>> SideAsync(bool live, CancellationToken token)
        {
            await using var command = Query($"""
                SELECT s.call_key,s.observed_at,s.session_key,s.plugin,s.source,s.model,s.recorded_at,
                       d.account_key,d.org_key,d.recorded_at,d.reason
                FROM cc_side_calls s LEFT JOIN claude_signal_decisions d ON d.id=(
                  SELECT id FROM claude_signal_decisions WHERE event_key=s.call_key AND recorded_at<=$k
                  ORDER BY id DESC LIMIT 1)
                WHERE {TokenScope.Core.Analytics.DeepSeekUsage.ClaudeOnly("s.model")} AND s.observed_at >= $since AND s.observed_at<=$t AND (s.recorded_at<=$k OR s.recorded_at IS NULL)
                ORDER BY s.observed_at;
                """);
            var side = new List<(ClaudeSideFact, string)>();
            await using var row = await command.ExecuteReaderAsync(token);
            while (await row.ReadAsync(token))
            {
                var at = Time(row, 1);
                DateTimeOffset? arrival = row.IsDBNull(6) ? null : Time(row, 6);
                DateTimeOffset? proof = row.IsDBNull(9) ? null : Time(row, 9);
                if (arrival is null && (live || k <= t || proof is null)) continue;
                var account = row.IsDBNull(10) ? identities.Resolve(ClaudeIdentityKind.Account, NullableString(row, 7)) : null;
                var org = row.IsDBNull(10) ? identities.Resolve(ClaudeIdentityKind.Organization, NullableString(row, 8)) : null;
                var model = ClaudeModelPricing.NormalizeModel(row.GetString(5));
                var kind = NullableString(row, 3) == "cache-keepwarm" ? "keep-warm"
                    : ClaudeQuotaSignalKeys.SafeLabel(NullableString(row, 4)) ?? "other";
                side.Add((new ClaudeSideFact(row.GetString(0), at,
                    arrival is { } received && proof is { } assigned ? Max(received, assigned) : arrival,
                    account, org, kind, model, null, arrival is null ? proof : null), row.GetString(2)));
            }
            return side;
        }

        private static DateTimeOffset Max(DateTimeOffset left, DateTimeOffset right) => left >= right ? left : right;
    }
}
