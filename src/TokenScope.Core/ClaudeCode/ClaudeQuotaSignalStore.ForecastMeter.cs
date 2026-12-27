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
        internal sealed record Meter(List<ClaudeUsageFact> Calls, List<ClaudeDecisionFact> Decisions,
            Dictionary<long, string> Charges, Dictionary<string, List<ClaudeUsageFact>> Main);

        internal async Task<(List<ClaudeUsageFact>, List<ClaudeDecisionFact>, List<ClaudeSideFact>)> MeterAsync(
            bool live, CancellationToken token)
        {
            var (calls, decisions, _, main) = await ResponsesAsync(token);
            var side = await SideAsync(live, token);
            return (calls, decisions, side.ConvertAll(call => Estimated(call.Fact, main.GetValueOrDefault(call.Session))));
        }

        internal async Task<Meter> ResponsesAsync(CancellationToken token)
        {
            var receipts = new Dictionary<long, ClaudeDecisionFact>();
            var charges = new Dictionary<long, string>();
            var decisions = new List<ClaudeDecisionFact>();
            await using (var command = Query($"""
                SELECT m.rowid,m.message_key,d.decision_id,d.account,d.evidence,d.rules,d.decided_at
                FROM cc_messages m LEFT JOIN cc_attribution_decisions d
                  ON d.message_key=m.message_key AND d.decided_at <= $k
                WHERE {_period}
                  AND {TokenScope.Core.Analytics.DeepSeekUsage.ClaudeOnly("m.model")};
                """))
            await using (var row = await command.ExecuteReaderAsync(token))
            {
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
            }

            var owners = await ReadOwnerProofsAsync(receipts, token);
            var calls = new List<ClaudeUsageFact>();
            var main = new Dictionary<string, List<ClaudeUsageFact>>(StringComparer.Ordinal);
            // Only rows actually accepted by the native ledger can revise a
            // charge. Before the flag, a retained original and the tuple still
            // in the ledger are witnesses. Unrelated copies are not revisions.
            await using (var command = Query($"""
                SELECT m.rowid,m.observed_at,m.model,m.speed,m.is_sidechain,m.session_id,
                       o.input_tokens,o.output_tokens,o.cache_write_5m_tokens,o.cache_write_1h_tokens,
                       o.cache_read_tokens,o.first_seen_at,o.accepted,o.rowid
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
                """))
            await using (var row = await command.ExecuteReaderAsync(token))
            {
                var sessions = new Dictionary<string, string>(StringComparer.Ordinal);
                long? last = null;
                while (await row.ReadAsync(token))
                {
                    var id = row.GetInt64(0);
                    var legacy = row.IsDBNull(12);
                    var parts = new ClaudeTokenParts(row.GetInt64(6), row.GetInt64(7), row.GetInt64(8),
                        row.GetInt64(9), row.GetInt64(10));
                    if (legacy && last == id && calls[^1].Parts == parts) continue;
                    var owner = owners.GetValueOrDefault(id);
                    var call = new ClaudeUsageFact(charges[id], Time(row, 1), Time(row, 11),
                        ClaudeModelPricing.NormalizeModel(row.GetString(2)),
                        NullableString(row, 3)?.ToLowerInvariant() ?? "unknown",
                        parts, row.GetBoolean(4))
                    {
                        ChargeRevision = legacy ? null : row.GetInt64(13),
                        AccountKey = receipts.GetValueOrDefault(id)?.AccountKey,
                        OrgKey = owner?.Org, Instance = owner?.Instance,
                        OwnerKey = owner?.Key, OwnerRecordedAt = owner?.RecordedAt,
                        ProofVisibleAt = owner?.VisibleAt
                        // Speed and a session-level overage event prove neither
                        // this response's payment route nor its settlement clock.
                    };
                    calls.Add(call);
                    if (!call.Subagent)
                    {
                        var session = row.GetString(5);
                        if (!sessions.TryGetValue(session, out var shortKey))
                            sessions[session] = shortKey = ClaudeQuotaSignalKeys.ShortHash(session)!;
                        if (!main.TryGetValue(shortKey, out var list)) main[shortKey] = list = [];
                        if (last == id) list[^1] = call;
                        else list.Add(call);
                    }
                    last = id;
                }
            }
            return new(calls, decisions, charges, main);
        }

        private async Task<Dictionary<long, OwnerProof?>> ReadOwnerProofsAsync(
            IReadOnlyDictionary<long, ClaudeDecisionFact> receipts, CancellationToken token)
        {
            // A direct owner is positional. A child may use only the segment
            // active in its actual parent file when the response was observed.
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
                  AND NOT EXISTS (SELECT 1 FROM cc_replayed_sources copy
                                  WHERE copy.message_key=s.message_key AND copy.source_path=s.source_path)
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
