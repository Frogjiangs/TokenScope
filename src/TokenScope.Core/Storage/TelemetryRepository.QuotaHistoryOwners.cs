using System.Buffers.Binary;
using System.Buffers.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Analytics;
using TokenScope.Core.Domain;
using TokenScope.Core.Parsing;

namespace TokenScope.Core.Storage;

public sealed partial class TelemetryRepository
{
    // One request only. Evidence can arrive, conflict or be revoked without changing any quota block.
    private sealed class QuotaHistoryOwners
    {
        private readonly List<Poll> _polls = [];
        private readonly Dictionary<long, Poll> _batches = [];
        private readonly List<Run> _runs = [];

        // Keep even unverified polls and those that lose the minute. Either can separate two runs.
        public void Observe(in QuotaHistoryRow row)
        {
            var kind = row.Kind;
            if (!string.Equals(kind.Source, QuotaSources.CodexAppServerV2, StringComparison.OrdinalIgnoreCase)) return;
            var poll = new Poll(kind, row.ObservedAt, row.UsedPercent, row.ResetsAt?.ToUnixTimeSeconds());
            if (kind is { IsPoll: true, Provenance: ProvenanceGrade.OfficialLive, Minutes: > 0 })
            {
                // Different readings of a slot can share a millisecond. Keep all candidates
                // until we can compare their values with the actual native observation.
                var ms = row.ObservedAt.ToUnixTimeMilliseconds();
                poll.Next = _batches.GetValueOrDefault(ms);
                _batches[ms] = poll;
            }
            _polls.Add(poll);
        }

        public readonly record struct Reading(double Used, long? Minutes, long? Reset)
        {
            // ParseWindow keeps the reading but leaves out values the sample cannot represent.
            // Apply that projection only to a possible peer, never to the window being claimed.
            public static Reading Peer(double used, long? minutes, long? reset) => new(used,
                minutes is >= 0 and <= int.MaxValue ? minutes : null,
                reset >= DateTimeOffset.MinValue.ToUnixTimeSeconds() && reset <= DateTimeOffset.MaxValue.ToUnixTimeSeconds()
                    ? reset : null);

            public bool Matches(MeterRow row, int slot) =>
                !row.IsNull(slot) && row.Double(slot) == Used
                && row.Int64OrNull(slot + 1) == Minutes
                && row.Int64OrNull(slot + 2) == Reset;
        }

        // Most event keys are already the keys requested by the collector. On a v12
        // collision the physical key changed, but the request is shared for the minute.
        private sealed class RequestKeys
        {
            private Dictionary<(long Minute, string Window, long? Reset), string>? _buckets;

            public string Get(string key, string window, DateTimeOffset at, long? reset)
            {
                if (!key.StartsWith("quota-v12:", StringComparison.Ordinal)) return key;
                var bucket = (at.UtcTicks / TimeSpan.TicksPerMinute, window, reset);
                if (!(_buckets ??= []).TryGetValue(bucket, out var request))
                    _buckets[bucket] = request = EventKeyFactory.CreateCodexQuotaPoll(QuotaSources.CodexAppServerV2,
                        window, reset is long seconds ? DateTimeOffset.FromUnixTimeSeconds(seconds) : null, at);
                return request;
            }
        }

        // Only live reads and irregular batches need material beyond the cached pair.
        public sealed class PollDetails
        {
            public string? EventKey;
            public long RowId;
            private List<Reading>? _peers;
            public void Add(Reading peer) => (_peers ??= new(1)).Add(peer);
            public bool Contains(Reading peer) => _peers?.Contains(peer) == true;
            public bool HasLegacyPeers => _peers is { Count: > 0 };
            public void ClearLegacy() { EventKey = null; RowId = 0; _peers = null; }
            // A repeat has already matched the plan, tick, scope and native account.
            // The remaining evidence is one actual write for each reported peer value.
            public Dictionary<Reading, bool>? PeerWrites;
            // Same-account single-window observations on the peer also need their own write proof.
            public Dictionary<Reading, bool>? PeerAloneWrites;
            public bool HasPeerProofData => PeerWrites is not null || PeerAloneWrites is not null;
        }

        private sealed class Poll(QuotaHistoryKind kind, DateTimeOffset at, double used, long? reset)
        {
            // The admitted minutes are already shared by every poll of this kind.
            public Reading Value => new(used, kind.Minutes, reset);
            public QuotaHistoryKind Kind => kind;
            public DateTimeOffset At => at;
            public Poll? Next;
            public bool Ambiguous;
            public Run? Owner;
            public string? Account { get; private set; }
            private byte _priority;
            private bool _seenWindow;
            private bool _seenOwnRow;
            private bool _stamped;
            private bool _paired; // The other cached reading matches an unstamped native peer.
            private bool _peerAloneConflict;
            private string? _peerAloneAccount;
            public PollDetails? Details;

            public bool NeedsOrder => Account is not null && _paired;
            public bool NeedsPeerProof => Details?.PeerWrites is not null;

            public void ConfirmPeerWrite(Reading value)
            {
                if (!_stamped || Details?.PeerWrites is not { } writes) return;
                if (writes.ContainsKey(value)) writes[value] = true;
                if (Details.PeerAloneWrites?.ContainsKey(value) == true) Details.PeerAloneWrites[value] = true;
            }

            // Every split-write repeat and same-account peer-only observation at this
            // priority must match an actual official write on the same tick, scope and plan.
            public bool HasBothWrites() =>
                _stamped
                && Details is { PeerWrites: { } writes }
                && !_peerAloneConflict
                && (_peerAloneAccount is null || _peerAloneAccount == Account)
                && !writes.ContainsValue(false)
                && (Details.PeerAloneWrites is null || !Details.PeerAloneWrites.ContainsValue(false));

            private Poll? Other(Poll head) =>
                head.Next is { Next: null } next ? (head == this ? next : head) : null;

            public bool Reversed(string first, string second, string otherWindow, long? otherReset, RequestKeys keys) =>
                string.CompareOrdinal(keys.Get(first, kind.WindowName, at, reset),
                    keys.Get(second, otherWindow, at, otherReset)) > 0;

            // Only Observe can nominate an owner. These rows, in insertion order, can veto it.
            public void Check(Poll head, string window, DateTimeOffset time, Reading sample, string? plan, string? scope,
                bool admitted, bool live, SqliteDataReader row, RequestKeys keys)
            {
                if (kind.WindowName == window)
                {
                    // Live selection identifies a particular row. A history run can
                    // only distinguish its series and tick, even across reset cycles.
                    var matches = plan == kind.RecordedPlan && Value == sample;
                    if (live && !matches) return;
                    if (admitted && time == at && scope == kind.Scope)
                    {
                        if (_seenOwnRow) Ambiguous = true;
                        _seenOwnRow = true;
                        if (scope is not null && !_stamped && (_paired || Details?.HasLegacyPeers == true || Details?.EventKey is not null))
                        {
                            (Details ??= new()).EventKey ??= row.GetString(8);
                            Details.RowId = row.GetInt64(9);
                        }
                    }
                    else if (matches)
                    {
                        // A pending or rejected lookalike at another tick or scope
                        // can be separated only by proof of the original write.
                        if (admitted || (time == at && scope == kind.Scope) || !_stamped) Ambiguous = true;
                    }
                    return;
                }
                if (plan != kind.RecordedPlan) return;
                if (_stamped && Details?.PeerWrites is { } writes)
                {
                    // Pending and rejected rows can confirm a write, never supply an owner.
                    // Check the same poll key and material as an admitted history row.
                    CheckPeerWrite(writes, window, time, sample, scope, admitted, row);
                    if (Details.PeerAloneWrites is { } alone)
                        CheckPeerWrite(alone, window, time, sample, scope, admitted, row);
                    return;
                }
                if (!(_paired && Other(head)?.Value == sample) && Details?.Contains(sample) != true) return;
                if (scope is null)
                {
                    // A legacy write can lose the minute key to any earlier occupant. If this
                    // point is itself legacy, it owns that key and must already have been stored.
                    // Unscoped pairs write primary first. A later primary at the
                    // same tick cannot have written this earlier secondary.
                    if (kind.Scope is null && (!_seenOwnRow || (time == at && window == "secondary"))) return;
                }
                // A scoped duplicate needs an existing identical fingerprint down to the tick.
                else
                {
                    if (kind.Scope is null || time != at || !_seenOwnRow) return;
                    if (scope == kind.Scope)
                    {
                        // One scoped transaction writes both windows. Compare the actual
                        // preceding sample, including other sources and observation times.
                        if (Details?.EventKey is not { } first) return;
                        if (Details.RowId == row.GetInt64(10)
                            && !Reversed(first, row.GetString(8), window, sample.Reset, keys)) return;
                    }
                }
                Ambiguous = true;
            }

            private void CheckPeerWrite(Dictionary<Reading, bool> writes, string window, DateTimeOffset time,
                Reading sample, string? scope, bool admitted, SqliteDataReader row)
            {
                if (!writes.TryGetValue(sample, out var seen)) return;
                if (time != at || scope != kind.Scope)
                {
                    if (admitted) Ambiguous = true;
                    return;
                }
                if (seen) Ambiguous = true;
                else if (sample.Minutes > 0 && sample.Reset is not null && row.GetBoolean(11)
                    && MatchesQuotaPoll(window, SqliteReadText.Timestamp(row, 4), time,
                        row.GetString(8), row.IsDBNull(12) ? null : row.GetString(12)))
                    writes[sample] = true;
            }

            public void Match(Poll head, MeterRow row, byte priority, ref Claim claim, string? plan)
            {
                if (priority < _priority) return;
                // A by-id result supersedes the default even when it omits this
                // window. At equal priority only items carrying it can disagree.
                if (priority > _priority)
                {
                    _priority = priority;
                    _seenWindow = false;
                    _stamped = _paired = _peerAloneConflict = false;
                    _peerAloneAccount = null;
                    Details = null;
                    Account = null;
                }
                var slot = kind.WindowName == "primary" ? 4 : 7;
                var peer = slot == 4 ? 7 : 4;
                if (row.IsNull(slot))
                {
                    if (!row.IsNull(peer) && !_peerAloneConflict)
                    {
                        var peerSlot = QuotaPollEvidence.Both ^ QuotaPollEvidence.Slot(kind.WindowName);
                        var peerAccount = claim.Fingerprint is not null && claim.Slots == peerSlot && plan == kind.RecordedPlan
                            ? claim.ForScope(kind, at) : null;
                        if (peerAccount is null || (_peerAloneAccount is not null && _peerAloneAccount != peerAccount))
                            _peerAloneConflict = true;
                        else
                        {
                            _peerAloneAccount = peerAccount;
                            var alone = (Details ??= new()).PeerAloneWrites ??= [];
                            alone[new(row.Double(peer), row.Int64OrNull(peer + 1), row.Int64OrNull(peer + 2))] = false;
                        }
                    }
                    return;
                }
                var account = claim.ForScope(kind, at);
                if (account is not null && (plan != kind.RecordedPlan || !Value.Matches(row, slot)))
                    account = null;
                // A matching stamp proves this particular write even if a different
                // value prevents the window as a whole from having a display owner.
                var wrote = (claim.Slots & QuotaPollEvidence.Slot(kind.WindowName)) != 0;
                if (wrote && account is not null && claim.Fingerprint is not null) _stamped = true;
                // Every observation at the winning priority must agree, including those without proof.
                Account = !_seenWindow || Account == account ? account : null;
                _seenWindow = true;
                if (Account is null) return;
                if (!wrote)
                {
                    // A repeat reporting this window but writing only its peer can
                    // agree with an exact write. It cannot establish one.
                    if (row.IsNull(peer)) Account = null;
                    else
                    {
                        var writes = (Details ??= new()).PeerWrites ??= [];
                        writes[new(row.Double(peer), row.Int64OrNull(peer + 1), row.Int64OrNull(peer + 2))] = false;
                    }
                    return;
                }
                // An exact write settles the order question even if an agreeing legacy
                // observation arrived first. Same-window ambiguities still apply.
                if (claim.Fingerprint is not null)
                {
                    _paired = false;
                    if (Details is not null)
                    {
                        if (!Details.HasPeerProofData) Details = null;
                        else Details.ClearLegacy();
                    }
                    return;
                }
                if (_stamped || row.IsNull(peer)) return;
                var value = Reading.Peer(row.Double(peer), row.Int64OrNull(peer + 1), row.Int64OrNull(peer + 2));
                if (Other(head) is { } other && other.Kind.WindowName != kind.WindowName && value == other.Value)
                    _paired = true;
                else (Details ??= new()).Add(value);
            }
        }

        // The query returns the ten-character account key and, for stamped
        // polls, its original reference. Never intern a timestamp per row.
        private record struct Claim(string? Account, int Slots, UInt128? Fingerprint)
        {
            // One claim per SQL row. Only the fingerprint check is shared between windows.
            private (long UtcTicks, string? Scope)? _last;
            private bool _verified;

            public string? ForScope(QuotaHistoryKind kind, DateTimeOffset at)
            {
                if (Fingerprint is null) return Account;
                if (kind.Scope is { Length: not 64 }) return null;
                var key = (at.UtcTicks, kind.Scope);
                if (_last != key)
                {
                    _verified = Fingerprint == QuotaPollEvidence.Fingerprint(at, kind.Scope);
                    _last = key;
                }
                return _verified ? Account : null;
            }

            public static Claim Read(SqliteDataReader reader, SqliteReadText strings)
            {
                if (reader.IsDBNull(2)) return default;
                var bytes = SQLitePCL.raw.sqlite3_column_blob(reader.Handle, 2);
                if (bytes.Length < 10) return default;
                var slots = QuotaPollEvidence.Both;
                UInt128? fingerprint = null;
                if (bytes.Length > 10)
                {
                    var reference = bytes[10..];
                    if (!reference.StartsWith("poll2:"u8) || reference.Length != 32 || reference[7] != ':'
                        || reference[6] is < (byte)'1' or > (byte)'3') return default;
                    // The live query compares the exact reference. A 16-byte tag has
                    // only two data bits in its last digit. Decoding ignores the other four.
                    if (!"AQgw"u8.Contains(reference[^3])) return default;
                    Span<byte> tag = stackalloc byte[16];
                    if (Base64.DecodeFromUtf8(reference[8..], tag, out _, out var written) != System.Buffers.OperationStatus.Done
                        || written != tag.Length) return default;
                    slots = reference[6] - '0';
                    fingerprint = BinaryPrimitives.ReadUInt128LittleEndian(tag);
                }
                var account = strings.Read(bytes[..10]);
                return IsNativeQuotaAccountKey(account) ? new(account, slots, fingerprint) : default;
            }
        }

        public async Task ResolveAsync(SqliteConnection connection, SqliteTransaction transaction,
            DateTimeOffset windowStart, DateTimeOffset windowEnd, CancellationToken token)
        {
            if (_batches.Count == 0) return;
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            if (await QuotaObservationLayoutAsync(command, token) is not { } packed) return;
            var time = packed ? "_observed_ms" : "observed_at";
            var fetched = packed ? "_fetched_ms" : "fetched_at";
            // Keep every matching item: even an unproved by-id item can suppress the default.
            // As in the v2 scope view, all active assertions (including applicable page links)
            // must name one hash. A direct native assertion must be among those same rows.
            // A closed singleton range is equality. It still seeks when ANALYZE has seen
            // only null revocation targets and estimates an equality would match every link.
            command.CommandText = $"""
                SELECT o.{time},
                       CASE o.collection_item WHEN 'rateLimitsByLimitId.codex' THEN 3
                            WHEN 'rateLimits' THEN 1 ELSE 2 END,
                       CASE WHEN o.limit_id = 'codex' AND o.{fetched} = o.{time}
                            AND o.collection_item IN ('rateLimitsByLimitId.codex', 'rateLimits')
                            THEN (SELECT CASE WHEN MIN(a.account_scope_hash) = MAX(a.account_scope_hash)
                                              THEN MAX(CASE WHEN a.scope_kind = $kind AND a.evidence_type = $evidence
                                                        AND length(a.account_scope_hash) = 10
                                                        THEN CASE WHEN a.evidence_ref GLOB '{QuotaPollEvidence.Pattern}'
                                                             THEN a.account_scope_hash || a.evidence_ref
                                                             ELSE a.account_scope_hash END END) END
                                  FROM codex_rate_limit_account_links a
                                  WHERE a.relation = 'asserts'
                                    AND NOT EXISTS (
                                        SELECT 1 FROM codex_rate_limit_account_links AS r
                                        WHERE r.relation = 'revokes' AND r.revokes_link_key BETWEEN a.link_key AND a.link_key)
                                    AND {CodexRateLimitScopePredicate}) END,
                       o.plan_type, o.primary_used_percent, o.primary_window_minutes, o.primary_resets_at_unix,
                       o.secondary_used_percent, o.secondary_window_minutes, o.secondary_resets_at_unix
                FROM codex_rate_limit_observations o
                WHERE o.{time} IN (SELECT value FROM json_each($times)) AND o.source = 'codex_app_server'
                  AND (o.collection_item LIKE 'rateLimitsByLimitId.%' OR o.collection_item = 'rateLimits');
                """;
            AddParameter(command, "$times", packed ? JsonSerializer.Serialize(_batches.Keys)
                : JsonSerializer.Serialize(_batches.Keys.Select(ms =>
                    CodexRateLimitObservationExtractor.FormatUtcMilliseconds(DateTimeOffset.FromUnixTimeMilliseconds(ms)))));
            AddParameter(command, "$kind", CodexRateLimitAccountEvidence.ScopeObservation);
            AddParameter(command, "$evidence", CodexRateLimitAccountEvidence.AppServerAccountHash);
            var strings = new SqliteReadText();
            await using (var reader = await command.ExecuteReaderAsync(token))
            {
                var row = new MeterRow(reader);
                while (await reader.ReadAsync(token))
                {
                    var ms = packed ? row.Int64(0) : SqliteReadText.Timestamp(reader, 0).ToUnixTimeMilliseconds();
                    var priority = (byte)row.Int64(1);
                    var claim = Claim.Read(reader, strings);
                    var plan = reader.IsDBNull(3) ? null : strings.Read(reader, 3);
                    var head = _batches[ms];
                    for (var poll = head; poll is not null; poll = poll.Next)
                        poll.Match(head, row, priority, ref claim, plan);
                }
            }

            command.Parameters.Clear();
            await CheckCompetitorsAsync(command, windowStart, windowEnd, token);
            FindRuns();
        }

        // Polls that were stored without a series are a line of their own beside the one that has one. Where both are of the
        // same login nobody else came in between, and neither line is broken by the other. Another login, one that nobody
        // knows and a break still end both.
        private void FindRuns()
        {
            Run? named = null, unnamed = null;
            foreach (var poll in _polls)
            {
                var kind = poll.Kind;
                if (poll.Ambiguous || poll.Account is null || (poll.NeedsPeerProof && !poll.HasBothWrites()))
                {
                    named = unnamed = null;
                    continue;
                }
                if (kind.BreakBefore || !Same(named)) named = null;
                if (kind.BreakBefore || !Same(unnamed)) unnamed = null;
                ref var current = ref (kind.SeriesKey is null ? ref unnamed : ref named);
                if (current?.Series != kind.SeriesKey) current = null;
                if (current is null) _runs.Add(current = new(kind.WindowName, kind.SeriesKey, poll.At, poll.Account));
                current.Through = poll.At;
                poll.Owner = current;

                bool Same(Run? run) => run is not null && run.Window == kind.WindowName && run.Account == poll.Account;
            }
        }

        // The history omits pending/rejected samples and clips the end milliseconds.
        // Check the covering time index once. For a complete pair the cached
        // readings suffice, and only an unstamped matching pair needs its row order.
        private async Task CheckCompetitorsAsync(SqliteCommand command, DateTimeOffset start, DateTimeOffset end,
            CancellationToken token)
        {
            command.CommandText = """
                SELECT observed_at, rowid FROM quota_samples INDEXED BY ix_quota_samples_quality_session_time
                WHERE quality_epoch = $quality_epoch AND provider = 'codex' AND session_id IS NULL
                  AND observed_at BETWEEN $from AND $through ORDER BY observed_at, rowid;
                """;
            AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
            const long ticks = TimeSpan.TicksPerMillisecond;
            AddParameter(command, "$from", QuotaTime(start.UtcTicks / ticks * ticks));
            AddParameter(command, "$through", QuotaTime((end.UtcTicks - 1) / ticks * ticks + ticks - 1));
            HashSet<long>? collisions = null;
            List<long>? scoped = null, unscoped = null, exactPairs = null;
            long previous = long.MinValue, firstRow = 0;
            int count = 0;
            await using (var reader = await command.ExecuteReaderAsync(token))
                while (await reader.ReadAsync(token))
                {
                    var ms = SqliteReadText.Timestamp(reader, 0).ToUnixTimeMilliseconds();
                    count = previous == ms ? count + 1 : 1;
                    previous = ms;
                    if (count == 1)
                    {
                        firstRow = reader.GetInt64(1);
                        continue;
                    }
                    if (!_batches.TryGetValue(ms, out var batch)) continue;
                    if (count == 2 && batch.Next is { Next: null } peer && peer.Kind.WindowName != batch.Kind.WindowName
                        && peer.At == batch.At && peer.Kind.Scope == batch.Kind.Scope)
                    {
                        if (peer.Kind.RecordedPlan == batch.Kind.RecordedPlan)
                        {
                            if (batch.NeedsPeerProof || peer.NeedsPeerProof) (exactPairs ??= []).Add(ms);
                            if (batch.NeedsOrder || peer.NeedsOrder)
                            {
                                var secondRow = reader.GetInt64(1);
                                if (batch.Kind.Scope is null) (unscoped ??= []).Add(secondRow);
                                else if (secondRow == firstRow + 1) (scoped ??= []).Add(secondRow);
                                // A hole alone proves nothing. Check for a surviving row in between.
                                else (collisions ??= []).Add(ms);
                            }
                        }
                        continue;
                    }
                    (collisions ??= []).Add(ms);
                }
            command.Parameters.Clear();
            if (exactPairs is not null)
                foreach (var ms in exactPairs)
                    if (collisions?.Contains(ms) != true)
                    {
                        var first = _batches[ms];
                        var second = first.Next!;
                        first.ConfirmPeerWrite(second.Value);
                        second.ConfirmPeerWrite(first.Value);
                    }
            var keys = new RequestKeys();
            if (unscoped is not null || scoped is not null)
            {
                // Unscoped writes follow parser order. Scoped writes sort by the
                // requested key, which can put either window first. For consecutive
                // pairs both rowids are known from the covering index.
                command.CommandText = """
                    SELECT q.observed_at, 'secondary', NULL, NULL FROM json_each($unscoped) t
                    CROSS JOIN quota_samples q ON q.rowid = t.value
                    WHERE q.window_name = 'primary'
                    UNION ALL
                    SELECT q.observed_at, p.window_name, p.event_key, q.event_key FROM json_each($scoped) t
                    CROSS JOIN quota_samples q ON q.rowid = t.value
                    CROSS JOIN quota_samples p ON p.rowid = q.rowid - 1
                    WHERE p.event_key > q.event_key OR p.event_key GLOB 'quota-v12:*' OR q.event_key GLOB 'quota-v12:*';
                    """;
                AddParameter(command, "$unscoped", unscoped is null ? "[]" : JsonSerializer.Serialize(unscoped));
                AddParameter(command, "$scoped", scoped is null ? "[]" : JsonSerializer.Serialize(scoped));
                await using var rows = await command.ExecuteReaderAsync(token);
                while (await rows.ReadAsync(token))
                {
                    var ms = SqliteReadText.Timestamp(rows, 0).ToUnixTimeMilliseconds();
                    if (collisions?.Contains(ms) == true) continue; // More than two rows after all.
                    var first = _batches[ms];
                    var second = first.Next!;
                    if (first.Kind.WindowName != rows.GetString(1)) (first, second) = (second, first);
                    if (first.NeedsOrder && (first.Kind.Scope is null || first.Reversed(
                        rows.GetString(2), rows.GetString(3), second.Kind.WindowName, second.Value.Reset, keys)))
                        first.Ambiguous = true;
                }
                command.Parameters.Clear();
            }
            if (collisions is not null)
                await CheckCollisionsAsync(command, collisions, ms => _batches[ms], keys, token);
        }

        // Live selection has already pinned one stamped row by exact event_key.
        // Verify only the winning-priority peer-only observations and actual
        // official peer writes at this tick, scope, and plan, without applying
        // history's same-window millisecond ambiguity veto to the selected row.
        public static async Task<bool> ConfirmsSplitWriteAsync(SqliteCommand command, QuotaSampleCandidate sample,
            string account, bool packed, string peerRef, Dictionary<Reading, bool> peerWrites, CancellationToken token)
        {
            var slot = sample.WindowName;
            var peer = slot == "primary" ? "secondary" : "primary";
            var time = packed ? "_observed_ms" : "observed_at";
            var fetched = packed ? "_fetched_ms" : "fetched_at";
            command.Parameters.Clear();
            command.CommandText = $"""
                SELECT CASE WHEN o.limit_id = 'codex' AND o.{fetched} = o.{time} AND o.plan_type IS $plan
                              AND s.account_state = 'scoped' AND s.account_scope_hash = $account
                            THEN (SELECT MAX(CASE WHEN a.evidence_ref = $peer_ref THEN 1
                                                  WHEN a.evidence_ref GLOB '{QuotaPollEvidence.Pattern}' THEN 2 END)
                                  FROM codex_rate_limit_account_links a
                                  WHERE {CodexRateLimitActiveLinkPredicate}
                                    AND a.scope_kind = $kind AND a.evidence_type = $evidence
                                    AND a.scope_ref = o.source_event_key) END,
                       o.{peer}_used_percent, o.{peer}_window_minutes, o.{peer}_resets_at_unix
                FROM codex_rate_limit_observations o
                JOIN codex_rate_limit_observation_scopes_v2 s ON s.source_event_key = o.source_event_key
                WHERE o.{time} = $at AND o.source = 'codex_app_server'
                  AND o.{slot}_used_percent IS NULL AND o.{peer}_used_percent IS NOT NULL
                  AND (o.collection_item = 'rateLimitsByLimitId.codex'
                       OR (o.collection_item = 'rateLimits' AND NOT EXISTS (
                           SELECT 1 FROM codex_rate_limit_observations b
                           WHERE b.{time} = $at AND b.source = 'codex_app_server'
                             AND b.collection_item LIKE 'rateLimitsByLimitId.%')));
                """;
            AddParameter(command, "$at", packed ? sample.ObservedAt.ToUnixTimeMilliseconds()
                : CodexRateLimitObservationExtractor.FormatUtcMilliseconds(sample.ObservedAt));
            AddParameter(command, "$plan", sample.PlanType);
            AddParameter(command, "$account", account);
            AddParameter(command, "$kind", CodexRateLimitAccountEvidence.ScopeObservation);
            AddParameter(command, "$evidence", CodexRateLimitAccountEvidence.AppServerAccountHash);
            AddParameter(command, "$peer_ref", peerRef);
            await using (var observations = await command.ExecuteReaderAsync(token))
            {
                while (await observations.ReadAsync(token))
                {
                    if (observations.IsDBNull(0) || observations.GetInt32(0) != 1) return false;
                    peerWrites[new(observations.GetDouble(1),
                        observations.IsDBNull(2) ? null : observations.GetInt64(2),
                        observations.IsDBNull(3) ? null : observations.GetInt64(3))] = false;
                }
            }

            command.Parameters.Clear();
            command.CommandText = """
                SELECT q.observed_at, q.used_percent, q.window_minutes, q.resets_at,
                       q.plan_type, a.account_scope_hash, a.admission_state = 'accepted',
                       q.event_key, q.provenance = 'OfficialLive',
                       CASE WHEN q.event_key GLOB 'quota-v12:*' THEN a.material_fingerprint END
                FROM quota_samples q INDEXED BY ix_quota_samples_quality_session_time
                JOIN quota_sample_admissions a ON a.event_key = q.event_key
                WHERE q.quality_epoch = $quality_epoch AND q.provider = 'codex' AND q.session_id IS NULL
                  AND q.observed_at BETWEEN $from AND $through
                  AND q.source = 'codex_app_server_v2' AND q.window_name = $peer
                  AND q.used_percent BETWEEN 0 AND 100 AND COALESCE(q.fetched_at, q.observed_at) = q.observed_at;
                """;
            AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
            const long ticks = TimeSpan.TicksPerMillisecond;
            var msStart = sample.ObservedAt.UtcTicks / ticks * ticks;
            AddParameter(command, "$from", QuotaTime(msStart));
            AddParameter(command, "$through", QuotaTime(msStart + ticks - 1));
            AddParameter(command, "$peer", peer);
            await using (var rows = await command.ExecuteReaderAsync(token))
            {
                while (await rows.ReadAsync(token))
                {
                    var plan = rows.IsDBNull(4) ? null : rows.GetString(4);
                    if (plan != sample.PlanType) continue;
                    DateTimeOffset? resetAt = rows.IsDBNull(3) ? null : SqliteReadText.Timestamp(rows, 3);
                    var reading = new Reading(rows.GetDouble(1),
                        rows.IsDBNull(2) ? null : rows.GetInt64(2),
                        resetAt?.ToUnixTimeSeconds());
                    if (!peerWrites.TryGetValue(reading, out var seen)) continue;
                    var at = SqliteReadText.Timestamp(rows, 0);
                    var scope = rows.IsDBNull(5) ? null : rows.GetString(5);
                    if (at != sample.ObservedAt || scope != sample.AdmissionScope)
                    {
                        if (rows.GetBoolean(6)) return false;
                        continue;
                    }
                    if (seen) return false;
                    if (reading.Minutes > 0 && resetAt.HasValue && rows.GetBoolean(8)
                        && MatchesQuotaPoll(peer, resetAt, at, rows.GetString(7),
                            rows.IsDBNull(9) ? null : rows.GetString(9)))
                        peerWrites[reading] = true;
                }
            }
            command.Parameters.Clear();
            return !peerWrites.ContainsValue(false);
        }

        // A live candidate has already passed the official poll and native link checks.
        // Only an unstamped claim needs the other stored samples in its millisecond.
        public static async Task<bool> HasLegacyCompetitionAsync(SqliteCommand command, QuotaSampleCandidate sample,
            PollDetails peers, CancellationToken token)
        {
            var kind = new QuotaHistoryKind(sample.WindowName, sample.Source, nameof(ProvenanceGrade.OfficialLive),
                null, false, sample.WindowMinutes, sample.PlanType, sample.AdmissionScope, IsPoll: true);
            var poll = new Poll(kind, sample.ObservedAt, sample.UsedPercent, sample.ResetsAt?.ToUnixTimeSeconds())
                { Details = peers };
            command.Parameters.Clear();
            await CheckCollisionsAsync(command, [sample.ObservedAt.ToUnixTimeMilliseconds()], _ => poll, new(), token, live: true);
            return poll.Ambiguous;
        }

        private static async Task CheckCollisionsAsync(SqliteCommand command, IEnumerable<long> collisions,
            Func<long, Poll> batch, RequestKeys keys, CancellationToken token, bool live = false)
        {
            command.CommandText = """
                SELECT q.observed_at, q.window_name, q.used_percent, q.window_minutes, q.resets_at,
                       q.plan_type, a.account_scope_hash, a.admission_state = 'accepted', q.event_key, q.rowid,
                       CASE WHEN a.account_scope_hash IS NOT NULL THEN
                           (SELECT p.rowid FROM quota_samples p WHERE p.rowid < q.rowid ORDER BY p.rowid DESC LIMIT 1)
                       END, q.provenance = 'OfficialLive',
                       CASE WHEN q.event_key GLOB 'quota-v12:*' THEN a.material_fingerprint END
                FROM json_each($times) t
                CROSS JOIN quota_samples q INDEXED BY ix_quota_samples_quality_session_time
                JOIN quota_sample_admissions a ON a.event_key = q.event_key
                WHERE q.quality_epoch = $quality_epoch AND q.provider = 'codex' AND q.session_id IS NULL
                  AND q.observed_at BETWEEN t.value || '0000Z' AND t.value || '9999Z'
                  AND q.source = 'codex_app_server_v2' AND q.window_name IN ('primary','secondary')
                  AND q.used_percent BETWEEN 0 AND 100 AND COALESCE(q.fetched_at, q.observed_at) = q.observed_at
                ORDER BY q.rowid;
                """;
            AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
            AddParameter(command, "$times", JsonSerializer.Serialize(collisions.Select(ms =>
                CodexRateLimitObservationExtractor.FormatUtcMilliseconds(DateTimeOffset.FromUnixTimeMilliseconds(ms))[..^1])));
            await using var rows = await command.ExecuteReaderAsync(token);
            while (await rows.ReadAsync(token))
            {
                var at = SqliteReadText.Timestamp(rows, 0);
                var window = rows.GetString(1);
                var sample = new Reading(rows.GetDouble(2), rows.IsDBNull(3) ? null : rows.GetInt64(3),
                    rows.IsDBNull(4) ? null : SqliteReadText.Timestamp(rows, 4).ToUnixTimeSeconds());
                var plan = rows.IsDBNull(5) ? null : rows.GetString(5);
                var scope = rows.IsDBNull(6) ? null : rows.GetString(6);
                var admitted = rows.GetBoolean(7);
                var head = batch(at.ToUnixTimeMilliseconds());
                for (var poll = head; poll is not null; poll = poll.Next)
                    if (live || poll.Account is not null)
                        poll.Check(head, window, at, sample, plan, scope, admitted, live, rows, keys);
            }
            command.Parameters.Clear();
        }

        private sealed class Run(string window, string? series, DateTimeOffset from, string account)
        {
            public string Window => window;
            public string? Series => series;
            public DateTimeOffset From => from;
            public DateTimeOffset Through;
            public string Account => account;
            public bool Visible;
            public List<DateTimeOffset>? Resets;
            public List<QuotaResetEvent>? AdditionalResets;
        }

        private Run? Find(QuotaHistoryPoint point)
        {
            if (point.Source != QuotaSources.CodexAppServerV2
                || !_batches.TryGetValue(point.ObservedAt.ToUnixTimeMilliseconds(), out var batch)) return null;
            for (var poll = batch; poll is not null; poll = poll.Next)
                if (poll.At == point.ObservedAt && poll.Kind.WindowName == point.WindowName
                    && poll.Kind.SeriesKey == point.SeriesKey) return poll.Owner;
            return null;
        }

        // A return to A's previous percentage is not a recovery of B's
        // readings. Only examine intervals the transient filter would remove.
        public bool CrossesLogin(QuotaHistoryPoint anchor, QuotaHistoryPoint[] points, int from, int through)
        {
            // A local reading names no login. A poll beside it on the unscoped line proves no change of login.
            if (anchor.SeriesKey is null) return false;
            var run = Find(anchor);
            for (var i = from; i <= through; i++)
                if (Find(points[i]) != run) return true;
            return false;
        }

        // Judge each verified run independently, before sampling. A preceding
        // login must neither supply the high reading nor veto a later deadline.
        public void AttributeResets(QuotaHistoryPoint[] ordered, bool[] marks)
        {
            if (_runs.Count == 0 || ordered.Length < 2 || ordered[0].SeriesKey is null) return;
            for (var first = 0; first < ordered.Length; )
            {
                var run = Find(ordered[first]);
                var end = first + 1;
                while (end < ordered.Length && Find(ordered[end]) == run) end++;
                if (run is not null && end - first > 1)
                {
                    var verified = first == 0 && end == ordered.Length ? marks : QuotaResets.Mark(
                        [.. ordered[first..end].Select(static p => (p.ObservedAt, (double?)p.UsedPercent, p.ResetsAt))]);
                    for (var j = first + 1; j < end; j++)
                    {
                        if (!verified[j - first]) continue;
                        var p = ordered[j];
                        (run.Resets ??= []).Add(p.ObservedAt);
                        if (!marks[j])
                            (run.AdditionalResets ??= []).Add(CreateQuotaResetEvent(ordered[j - 1], p, includeAccounts: true));
                    }
                }
                first = end;
            }
        }

        public QuotaHistoryAccountRun[] VisibleRuns(QuotaHistoryPoint[] points)
        {
            foreach (var point in points)
                if (Find(point) is { } run) run.Visible = true;
            return [.. _runs.Where(r => r.Visible || r.Resets is not null).Select(r =>
                new QuotaHistoryAccountRun(r.Window, r.Series, r.From, r.Through, r.Account)
                {
                    ResetTimes = r.Resets ?? [],
                    AdditionalResets = r.AdditionalResets
                })];
        }
    }
}
