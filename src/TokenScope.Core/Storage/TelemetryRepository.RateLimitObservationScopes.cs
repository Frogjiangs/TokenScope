using System.Text;
using Microsoft.Data.Sqlite;

namespace TokenScope.Core.Storage;

public sealed partial class TelemetryRepository
{
    // The status and forecast readers resolve the same append-only evidence
    // as the public v2 scope view, using the caller's single read snapshot.
    private static async Task<CodexObservationScopeIndex> ReadCodexObservationScopeIndexAsync(
        SqliteCommand command, CancellationToken cancellationToken,
        DateTimeOffset? until = null, bool live = false, DateTimeOffset? from = null)
    {
        // Evaluate revocations once over the small link ledger, not while
        // revisiting the scope view for every count, minimum and group key.
        var byObservation = new Dictionary<string, List<StatusAccountLink>>(StringComparer.Ordinal);
        var byPage = new Dictionary<string, List<StatusAccountLink>>(StringComparer.Ordinal);
        // The status projection has no historical cutoff. For a replay, a
        // dated assertion becomes known at its evidence time. Without such a
        // witness the recorded link is the first available evidence.
        // Observations of the last hour need only the links to themselves and
        // to their pages, with every revocation of those.
        var (observed, scope) = from is null ? ("", "") : ("""
            observed AS MATERIALIZED (
                SELECT source_event_key, thread_id || '|' || COALESCE(page_id, '') AS page
                FROM codex_rate_limit_observations WHERE _observed_ms >= $link_from
            ),
            asserted AS MATERIALIZED (
                SELECT l.link_key FROM (SELECT source_event_key AS ref FROM observed) o
                JOIN codex_rate_limit_account_links l ON l.scope_kind = 'observation' AND l.scope_ref = o.ref
                UNION
                SELECT l.link_key FROM (SELECT DISTINCT page AS ref FROM observed WHERE page IS NOT NULL) p
                JOIN codex_rate_limit_account_links l ON l.scope_kind = 'thread_page' AND l.scope_ref = p.ref
            ),
            """, """
            WHERE link_key IN (SELECT link_key FROM asserted)
               OR revokes_link_key IN (SELECT link_key FROM asserted)
            """);
        command.CommandText = $"""
            WITH {observed}
            links AS MATERIALIZED (
                SELECT *, CASE WHEN $link_live THEN MAX(recorded_at, COALESCE(evidence_observed_at, ''))
                               ELSE COALESCE(evidence_observed_at, recorded_at) END AS known_at
                FROM codex_rate_limit_account_links {scope}
            ),
            revoked AS MATERIALIZED (
                SELECT revokes_link_key, MIN(known_at) AS revoked_at
                FROM links
                WHERE relation = 'revokes' AND revokes_link_key IS NOT NULL
                  AND ($link_until IS NULL OR known_at <= $link_until)
                GROUP BY revokes_link_key
            )
            SELECT a.scope_kind, a.scope_ref, a.effective_from_ordinal, a.account_scope_hash,
                   a.known_at, r.revoked_at, a.evidence_type
            FROM links AS a
            LEFT JOIN revoked AS r ON r.revokes_link_key = a.link_key
            WHERE a.relation = 'asserts' AND ($link_until IS NULL OR a.known_at <= $link_until)
              AND a.scope_kind IN ('observation', 'thread_page');
            """;
        AddParameter(command, "$link_live", live);
        AddParameter(command, "$link_until", until is { } end
            ? Parsing.CodexRateLimitObservationExtractor.FormatUtcMilliseconds(end) : null);
        if (from is { } since) AddParameter(command, "$link_from", since.ToUnixTimeMilliseconds());
        // Thousands of links repeat a few kinds, account hashes and evidence types.
        var strings = new SqliteReadText();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                if (until is null && !reader.IsDBNull(5)) continue;
                var direct = strings.Read(reader, 0) == "observation";
                var map = direct ? byObservation : byPage;
                var key = reader.GetString(1);
                if (!map.TryGetValue(key, out var entries))
                {
                    entries = new List<StatusAccountLink>(1);
                    map.Add(key, entries);
                }
                var hash = strings.Read(reader, 3);
                var native = until is null || hash.Length == 10 && hash.All(char.IsAsciiHexDigitLower)
                    && strings.Read(reader, 6) == (direct ? Domain.CodexRateLimitAccountEvidence.AppServerAccountHash
                        : Domain.CodexRateLimitAccountEvidence.RolloutCreatorAccountHash);
                entries.Add(new(hash, direct || reader.IsDBNull(2) ? null : reader.GetInt64(2),
                    until is null ? default : ReadLinkTime(reader, 4),
                    reader.IsDBNull(5) ? null : ReadLinkTime(reader, 5), native));
            }
        }

        return new(byObservation, byPage);
    }

    private static DateTimeOffset ReadLinkTime(SqliteDataReader reader, int index) =>
        SqliteReadText.TryUtc(reader, index, out var time) ? time : reader.GetDateTimeOffset(index);

    private sealed class CodexObservationScopeIndex(
        Dictionary<string, List<StatusAccountLink>> byObservation,
        Dictionary<string, List<StatusAccountLink>> byPage)
    {
        // Most rollout rows have page evidence only. Skip allocating their
        // unique event keys when a direct match is impossible. A hash hit
        // still goes through the full ordinal lookup in Resolve, including
        // conflicts and revocations. All non-canonical keys use that path too.
        private static readonly System.Buffers.SearchValues<byte> Hex =
            System.Buffers.SearchValues.Create("0123456789ABCDEF"u8);
        private readonly HashSet<int> _directHashes = byObservation.Keys
            .Select(key => SqliteReadText.ByteHash(Encoding.UTF8.GetBytes(key))).ToHashSet();
        // Built here, before two forecast ranges share this index: it is
        // never written again.
        private readonly Dictionary<NativeKey, List<StatusAccountLink>> _direct =
            byObservation.ToDictionary(entry => NativeKey.Parse(entry.Key), entry => entry.Value);

        public List<StatusAccountLink>? Direct(NativeKey key) => _direct.TryGetValue(key, out var links) ? links : null;

        public List<StatusAccountLink>? Page(string page) => byPage.TryGetValue(page, out var links) ? links : null;

        public string? ReadDirectKey(SqliteDataReader row, int index)
        {
            if (_directHashes.Count == 0) return null;
            var bytes = SQLitePCL.raw.sqlite3_column_blob(row.Handle, index);
            return bytes.Length == 32 && !bytes.ContainsAnyExcept(Hex)
                && !_directHashes.Contains(SqliteReadText.ByteHash(bytes))
                ? null : row.GetString(index);
        }

        public StatusAccounts Resolve(string? key, string? page, long? ordinal) =>
            Combine(key is null ? null : byObservation.GetValueOrDefault(key), page is null ? null : Page(page), ordinal);

        public static StatusAccounts Combine(
            List<StatusAccountLink>? direct, List<StatusAccountLink>? positioned, long? ordinal)
        {
            var result = new StatusAccounts();
            if (direct is not null) result.Include(direct, null);
            if (!result.Conflict && positioned is not null) result.Include(positioned, ordinal);
            if (result.AvailableAt is null) result.Hash = null;
            if (result.HasRevocations && !result.Conflict)
            {
                if (direct is not null) result.ApplyCorrections(direct, null);
                if (positioned is not null) result.ApplyCorrections(positioned, ordinal);
            }
            return result;
        }
    }

    private readonly record struct StatusAccountLink(string Hash, long? FromOrdinal,
        DateTimeOffset KnownAt, DateTimeOffset? RevokedAt, bool Native);

    private struct StatusAccounts
    {
        public string? Hash;
        public bool Conflict;
        public bool HasRevocations;
        public DateTimeOffset? AvailableAt;

        public void Include(List<StatusAccountLink> links, long? ordinal)
        {
            foreach (var link in links)
            {
                if (link.FromOrdinal is { } from && (ordinal is not { } current || current < from))
                {
                    continue;
                }
                if (link.RevokedAt.HasValue)
                {
                    HasRevocations = true;
                    continue;
                }
                if (Hash is not null && !string.Equals(Hash, link.Hash, StringComparison.Ordinal))
                {
                    Conflict = true;
                    return;
                }
                Hash = link.Hash;
                if (link.Native && (AvailableAt is null || link.KnownAt < AvailableAt)) AvailableAt = link.KnownAt;
            }
        }

        // Resolving a previous contradiction requires its revocation. A
        // revoked redundant assertion of the same identity adds no delay.
        public void ApplyCorrections(List<StatusAccountLink> links, long? ordinal)
        {
            foreach (var link in links)
                if (link.RevokedAt is { } at && link.Hash != Hash && at >= link.KnownAt
                    && (link.FromOrdinal is null || ordinal >= link.FromOrdinal)
                    && (AvailableAt is null || AvailableAt < at)) AvailableAt = at;
        }
    }
}
