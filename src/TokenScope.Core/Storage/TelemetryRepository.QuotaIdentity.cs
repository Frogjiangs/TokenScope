using Microsoft.Data.Sqlite;
using TokenScope.Core.Domain;
using TokenScope.Core.Parsing;

namespace TokenScope.Core.Storage;

public sealed partial class TelemetryRepository
{
    private static async Task<bool?> QuotaObservationLayoutAsync(SqliteCommand command, CancellationToken token)
    {
        // The independent observation collector may not have started yet.
        // Reading a ring must neither create a ledger nor depend on a forecast.
        command.Parameters.Clear();
        command.CommandText = """
            SELECT EXISTS (SELECT 1 FROM pragma_table_xinfo('codex_rate_limit_observations')
                           WHERE name='_observed_ms')
            WHERE (SELECT COUNT(*) FROM sqlite_schema
                   WHERE (type='table' AND name IN ('codex_rate_limit_observations','codex_rate_limit_account_links'))
                      OR (type='view' AND name='codex_rate_limit_observation_scopes_v2')) = 3;
            """;
        return await command.ExecuteScalarAsync(token) is long packed ? packed != 0 : null;
    }

    private static bool MatchesQuotaPoll(string window, DateTimeOffset? reset, DateTimeOffset fetchedAt,
        string eventKey, string? fingerprint)
    {
        var bucket = EventKeyFactory.CreateCodexQuotaPoll(QuotaSources.CodexAppServerV2, window, reset, fetchedAt);
        return eventKey == bucket || fingerprint is not null && eventKey == QuotaCollisionKeyV12(bucket, fingerprint);
    }

    private static bool IsNativeQuotaAccountKey(string hash)
    {
        if (hash.Length != 10) return false;
        foreach (var ch in hash)
            if (!char.IsAsciiHexDigitLower(ch)) return false;
        return true;
    }

    private static async Task ResolveLiveQuotaIdentitiesAsync(SqliteCommand command,
        List<QuotaSampleCandidate> candidates, DateTimeOffset now, bool lastOwners, CancellationToken token)
    {
        if (await QuotaObservationLayoutAsync(command, token) is not { } packed) return;
        for (var i = 0; i < candidates.Count; i++)
        {
            var sample = candidates[i];
            // What was current when its window was read last still says whose that reading is.
            var at = lastOwners ? candidates.Where(c => c.WindowName == sample.WindowName).Max(c => c.FetchedAt) : now;
            if (sample.Provenance != ProvenanceGrade.OfficialLive || IsStale(sample, at)
                || sample.FetchedAt != sample.ObservedAt || sample.FetchedAt > now
                || sample.WindowName is not ("primary" or "secondary")
                || sample.WindowMinutes is not > 0 || sample.ResetsAt is null
                || sample.Source is not (QuotaSources.CodexLocalJsonl or QuotaSources.CodexAppServerV2))
                continue;
            candidates[i] = await ResolveLiveQuotaIdentityAsync(command, sample, packed, token);
        }
    }

    private static async Task<QuotaSampleCandidate> ResolveLiveQuotaIdentityAsync(SqliteCommand command,
        QuotaSampleCandidate sample, bool packed, CancellationToken token)
    {
        var poll = sample.Source == QuotaSources.CodexAppServerV2;
        if (poll)
        {
            if (sample.SessionId is not null || !MatchesQuotaPoll(sample.WindowName, sample.ResetsAt,
                    sample.FetchedAt, sample.EventKey, sample.MaterialFingerprint))
                return sample;
        }
        else if (string.IsNullOrWhiteSpace(sample.SessionId)) return sample;

        // Time only locates the batch. For polls require the canonical item
        // selected by the client, never the default of a different limit.
        // For rollouts verify the parser's event key below, not a nearby row
        // or a session-wide guess (including a copied fork prefix).
        var time = packed ? "_observed_ms" : "observed_at";
        var slot = sample.WindowName;
        // A stamped match wins over a legacy link. A stamp for the other
        // window alone is distinguishable from missing or invalid evidence.
        var proof = poll
            ? $"""
              MAX(CASE WHEN a.evidence_ref IN ($only, $both) THEN 2
                       WHEN a.evidence_ref IS NULL OR a.evidence_ref NOT GLOB '{QuotaPollEvidence.Pattern}' THEN 1
                       WHEN a.evidence_ref = $peer THEN 0 END)
              """
            : "1";
        var peerColumns = !poll ? "" : slot == "primary"
            ? ", o.secondary_used_percent, o.secondary_window_minutes, o.secondary_resets_at_unix"
            : ", o.primary_used_percent, o.primary_window_minutes, o.primary_resets_at_unix";
        var sourceMatch = poll
            ? $"""
              o.source = 'codex_app_server' AND o.fetched_at = o.observed_at
              AND o.{slot}_used_percent IS NOT NULL
              AND (o.collection_item = 'rateLimitsByLimitId.codex'
                   OR (o.collection_item = 'rateLimits' AND NOT EXISTS (
                       SELECT 1 FROM codex_rate_limit_observations b
                       WHERE b.{time} = $at AND b.source = 'codex_app_server'
                         AND b.collection_item LIKE 'rateLimitsByLimitId.%')))
              """
            : """
              o.source = 'codex_jsonl' AND o.thread_id = $session
              AND o.origin_thread_id = o.thread_id AND o.first_event_key IS NOT NULL
              """;
        command.Parameters.Clear();
        command.CommandText = $"""
            SELECT o.first_event_key, s.account_state, s.account_scope_hash,
                   CASE WHEN o.limit_id = 'codex' AND o.plan_type IS $plan
                          AND o.{slot}_used_percent = $used AND o.{slot}_window_minutes = $minutes
                          AND o.{slot}_resets_at_unix = $reset
                        THEN (SELECT {proof} FROM codex_rate_limit_account_links a
                              WHERE {CodexRateLimitActiveLinkPredicate}
                                AND a.scope_kind = $kind AND a.evidence_type = $evidence
                                {(poll ? "AND a.scope_ref = o.source_event_key" : "")}) END
                   {peerColumns}
            FROM codex_rate_limit_observations o
            JOIN codex_rate_limit_observation_scopes_v2 s ON s.source_event_key = o.source_event_key
            WHERE o.{time} = $at AND {sourceMatch};
            """;
        AddParameter(command, "$at", packed ? sample.ObservedAt.ToUnixTimeMilliseconds()
            : CodexRateLimitObservationExtractor.FormatUtcMilliseconds(sample.ObservedAt));
        string? peerRef = null;
        if (poll)
        {
            if (sample.AdmissionScope is { Length: not 64 }) return sample;
            var fingerprint = QuotaPollEvidence.Fingerprint(sample.ObservedAt, sample.AdmissionScope);
            var window = QuotaPollEvidence.Slot(slot);
            peerRef = QuotaPollEvidence.Reference(fingerprint, QuotaPollEvidence.Both ^ window);
            AddParameter(command, "$only", QuotaPollEvidence.Reference(fingerprint, window));
            AddParameter(command, "$both", QuotaPollEvidence.Reference(fingerprint, QuotaPollEvidence.Both));
            AddParameter(command, "$peer", peerRef);
        }
        else AddParameter(command, "$session", sample.SessionId);
        AddParameter(command, "$plan", sample.PlanType);
        AddParameter(command, "$used", sample.UsedPercent);
        AddParameter(command, "$minutes", sample.WindowMinutes);
        AddParameter(command, "$reset", sample.ResetsAt?.ToUnixTimeSeconds());
        AddParameter(command, "$kind", poll ? CodexRateLimitAccountEvidence.ScopeObservation
            : CodexRateLimitAccountEvidence.ScopeThreadPage);
        AddParameter(command, "$evidence", poll ? CodexRateLimitAccountEvidence.AppServerAccountHash
            : CodexRateLimitAccountEvidence.RolloutCreatorAccountHash);

        string? key = null;
        string? peerKey = null;
        var unproved = false;
        var stamped = false;
        var peerMismatch = false;
        Dictionary<QuotaHistoryOwners.Reading, bool>? peerWrites = null;
        QuotaHistoryOwners.PollDetails? legacyPeers = null;
        await using var rows = await command.ExecuteReaderAsync(token);
        while (await rows.ReadAsync(token))
        {
            if (!poll)
            {
                var first = rows.GetString(0);
                var eventKey = slot == "primary" ? first : EventKeyFactory.Create(first, "quota:secondary");
                if (sample.EventKey != eventKey) continue;
            }
            if (rows.GetString(1) == "conflict") return sample with { AccountConflict = true };
            // A missing or mismatched proof vetoes attribution, but a
            // later row at the same priority can still report a conflict.
            if (rows.GetString(1) != "scoped" || rows.IsDBNull(2) || rows.IsDBNull(3))
            {
                unproved = true;
                continue;
            }
            var hash = rows.GetString(2);
            if (!IsNativeQuotaAccountKey(hash))
            {
                unproved = true;
                continue;
            }
            var strength = rows.GetInt32(3);
            if (strength == 0)
            {
                // This item cannot supply a key. Check it with the original
                // writer after all items have been seen, in either order.
                if (rows.IsDBNull(4) || (peerKey is not null && peerKey != hash))
                    peerMismatch = true;
                else
                {
                    peerKey = hash;
                    (peerWrites ??= [])[new(rows.GetDouble(4),
                        rows.IsDBNull(5) ? null : rows.GetInt64(5),
                        rows.IsDBNull(6) ? null : rows.GetInt64(6))] = false;
                }
                continue;
            }
            if (key is not null && key != hash) return sample with { AccountConflict = true };
            key = hash;
            if (!poll || unproved || stamped) continue;
            if (strength == 2)
            {
                // An exact write settles the selected row across agreeing items.
                // Still check every remaining item for missing proof or conflicts.
                stamped = true;
                continue;
            }
            // Even a single-window legacy poll can have a same-window competitor.
            legacyPeers ??= new() { EventKey = sample.EventKey };
            if (!rows.IsDBNull(4))
                legacyPeers.Add(QuotaHistoryOwners.Reading.Peer(rows.GetDouble(4),
                    rows.IsDBNull(5) ? null : rows.GetInt64(5), rows.IsDBNull(6) ? null : rows.GetInt64(6)));
        }
        if (unproved) return sample;
        if (peerMismatch || peerWrites is not null)
        {
            if (peerMismatch || !stamped || key is null || peerKey != key || peerWrites is null || peerRef is null)
                return sample;
            await rows.DisposeAsync();
            if (!await QuotaHistoryOwners.ConfirmsSplitWriteAsync(
                    command, sample, key, packed, peerRef, peerWrites, token))
                return sample;
        }
        else if (!stamped && legacyPeers is not null)
        {
            await rows.DisposeAsync();
            if (await QuotaHistoryOwners.HasLegacyCompetitionAsync(command, sample, legacyPeers, token)) return sample;
        }
        return sample with { AccountKey = key };
    }
}
