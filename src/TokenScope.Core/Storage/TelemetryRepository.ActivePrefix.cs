using Microsoft.Data.Sqlite;
using TokenScope.Core.Domain;
using TokenScope.Core.History;
using TokenScope.Core.Hosting;
using TokenScope.Core.IO;
using TokenScope.Core.Parsing;

namespace TokenScope.Core.Storage;

public sealed partial class TelemetryRepository
{
    internal ActiveHistoryLane ActiveTokens { get; } = new();
    internal ActiveHistoryLane ActiveQuota { get; } = new();
    internal event Action? ActiveSourceAdvanced;
    internal event Action<string>? ActiveSourcePathAdvanced;
    // Null keeps every active-lane proof a whole-prefix proof.
    internal VerifiedPrefixCache? ActiveVerifiedPrefixes { get; set; }
    private ActiveHistoryManifest _activeManifest = ActiveHistoryManifest.Empty;
    private int _activeLineLimit;
    internal ActiveHistoryManifest ActiveManifest => Volatile.Read(ref _activeManifest);

    internal void NotifyActiveSource(string path)
    {
        ActiveTokens.Notify(path);
        ActiveQuota.Notify(path);
        ActiveSourcePathAdvanced?.Invoke(path);
        ActiveSourceAdvanced?.Invoke();
    }

    internal async Task<bool> HasActiveOversizedSourcesAsync(HistoryBackfillOptions options, CancellationToken token)
    {
        await using var connection = await OpenAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT h.source_path,m.source_path FROM history_backfill_files h
            LEFT JOIN source_continuity_markers m ON m.source_path=h.source_path
                AND m.quality_epoch=h.quality_epoch AND m.scope='history-active-identity'
            WHERE h.quality_epoch=$epoch AND h.replay_contract_version=$contract AND h.skipped_oversized_lines>0;
            """;
        AddParameter(command, "$epoch", CurrentQualityEpoch);
        AddParameter(command, "$contract", CurrentHistoryReplayContract);
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
            if (!reader.IsDBNull(1) || ActiveTokens.Owns(reader.GetString(0), options)) return true;
        return false;
    }

    internal async Task RestoreActiveSourcesAsync(ActiveHistoryLane lane,
        HistoryBackfillOptions options, CancellationToken token)
    {
        // Every turn of an active lane comes through here before it reads with these options.
        Volatile.Write(ref _activeLineLimit, Math.Min(options.MaxLineBytes, 16 * 1024 * 1024));
        if (lane.Restored) return;
        await FlushSourceProgressAsync(token);
        await using var connection = await OpenAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            WITH known AS (
                SELECT c.source_path FROM collector_checkpoints c JOIN source_lifecycle l
                  ON l.source_path=c.source_path AND l.state='present'
                WHERE c.quality_epoch=$epoch
                UNION
                SELECT source_path FROM history_backfill_files
                WHERE quality_epoch=$epoch AND replay_contract_version=$contract
            )
            SELECT k.source_path, MAX(COALESCE(c.file_length,0),COALESCE(h.file_length,0)),
                   h.byte_offset,h.state,h.pending_reason,b.byte_offset,q.byte_offset,
                   c.pending_reason,d.byte_offset,invalid.byte_offset,collector.fingerprint
            FROM known k
            LEFT JOIN collector_checkpoints c ON c.source_path=k.source_path AND c.quality_epoch=$epoch
            LEFT JOIN history_backfill_files h ON h.source_path=k.source_path
                AND h.quality_epoch=$epoch AND h.replay_contract_version=$contract
            LEFT JOIN source_continuity_markers collector ON collector.source_path=k.source_path
                AND collector.scope='collector' AND collector.quality_epoch=$epoch
            LEFT JOIN source_continuity_markers b ON b.source_path=k.source_path
                AND b.scope='history' AND b.quality_epoch=$epoch
            LEFT JOIN source_continuity_markers q ON q.source_path=k.source_path
                AND q.scope='quota-history' AND q.quality_epoch=$epoch
            LEFT JOIN source_continuity_markers d ON d.source_path=k.source_path
                AND d.scope IN ('quota-history-discard','quota-history-discard-non-token')
                AND d.quality_epoch=$epoch
            LEFT JOIN source_continuity_markers invalid ON invalid.source_path=k.source_path
                AND invalid.scope=$invalid AND invalid.quality_epoch=$epoch
            ORDER BY c.updated_at DESC, h.updated_at DESC;
            """;
        AddParameter(command, "$epoch", CurrentQualityEpoch);
        AddParameter(command, "$contract", CurrentHistoryReplayContract);
        var isToken = lane == ActiveTokens;
        AddParameter(command, "$invalid", (isToken ? "history" : CodexQuotaHistoryBackfill.ContinuityScope) + "-invalidated");
        await using var reader = await command.ExecuteReaderAsync(token);
        var knownSources = false;
        var inventory = new List<(string, ActiveFileProgress)>();
        while (await reader.ReadAsync(token))
        {
            knownSources = true;
            var path = reader.GetString(0);
            if (!CodexHistoryBackfill.IsActivePath(path, options, checkReparse: false)) continue;
            var file = new FileInfo(path);
            if (!file.Exists) continue;
            var length = file.Length;
            var column = isToken ? 2 : 6;
            var offset = reader.IsDBNull(column) ? 0 : reader.GetInt64(column);
            var state = reader.IsDBNull(3) ? null : reader.GetString(3);
            var deferred = !reader.IsDBNull(4)
                && reader.GetString(4).StartsWith("targeted_root_deferred:", StringComparison.Ordinal);
            var invalid = !reader.IsDBNull(9) || isToken && (state == "invalidated" && !deferred
                || offset > 0 && (reader.IsDBNull(5) || reader.GetInt64(5) != offset));
            // Report the visible size, but only a known unfinished cursor or a collector
            // signal admits work. Unannounced growth of a sealed file waits for discovery.
            var sealedCursor = !invalid && reader.GetInt64(1) == offset && (isToken ? state == "complete"
                : !reader.IsDBNull(6) && reader.IsDBNull(8));
            var complete = sealedCursor && length == offset;
            var legacy = isToken && offset == 0 && !reader.IsDBNull(10)
                && SourceContinuityFingerprint.IsLegacyVersion1(reader.GetString(10));
            var enqueue = !legacy && !invalid && (!sealedCursor || !reader.IsDBNull(7));
            var reason = legacy ? "waiting" : invalid ? "invalidated" : complete ? null
                : enqueue ? "budget_paused" : "waiting";
            inventory.Add((path, new(length, offset, reason, Complete: complete)));
            if (enqueue) lane.Queue(path);
        }
        if (knownSources) lane.Discover(inventory, options);
        lane.Restored = true;
    }

    internal async Task PublishActiveManifestAsync(DateTimeOffset? next, CancellationToken token)
    {
        if (!ActiveTokens.Discovered && !ActiveQuota.Discovered) return;
        var epoch = SnapshotRevisions?.Capture().ScopeEpoch ?? 0;
        await using var connection = await OpenAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT 1 FROM history_backfill_issues i
            JOIN token_samples t ON t.event_key=i.message AND t.is_baseline=1 AND t.quality_epoch=i.quality_epoch
            JOIN history_backfill_files h ON h.source_path=i.source_path AND h.quality_epoch=i.quality_epoch
                AND h.replay_contract_version=i.replay_contract_version AND h.byte_offset>=i.byte_offset
            WHERE i.kind='pending_baseline_promotion' AND i.quality_epoch=$epoch
              AND i.replay_contract_version=$contract LIMIT 1;
            """;
        AddParameter(command, "$epoch", CurrentQualityEpoch);
        AddParameter(command, "$contract", CurrentHistoryReplayContract);
        var pending = await command.ExecuteScalarAsync(token) is not null;
        var previous = ActiveManifest;
        ActiveHistoryManifest manifest;
        try
        {
            manifest = new(previous.ManifestAt, ActiveTokens.Snapshot(next), ActiveQuota.Snapshot(next), pending);
        }
        catch (OverflowException)
        {
            manifest = ActiveHistoryManifest.Empty with { Overflow = true };
        }
        manifest = manifest with { ScopeEpoch = epoch };
        if (SnapshotRevisions is { } tracker && tracker.Capture().ScopeEpoch != epoch) return;
        var comparable = manifest with
        {
            Token = manifest.Token with { NextAttemptAt = previous.Token.NextAttemptAt },
            Quota = manifest.Quota with { NextAttemptAt = previous.Quota.NextAttemptAt }
        };
        if (comparable == previous)
        {
            if (manifest != previous) Volatile.Write(ref _activeManifest, manifest);
            return;
        }
        Volatile.Write(ref _activeManifest, manifest with { ManifestAt = DateTimeOffset.UtcNow });
        SnapshotRevisions?.Advance(SnapshotSource.Backfill);
    }

    // On these connections only, integration specs install temporary abort triggers.
    internal Action<SqliteConnection>? ActiveWriteConnectionOpened { get; init; }

    // Invalidation is independent of the trusted cursor. Keep its original proof
    // available for repair even if a later file reuses this path after restart.
    internal async Task InvalidateActiveSourceAsync(string scope, string path, long offset,
        SourceContinuityMarker? expected, CancellationToken token)
    {
        await using var connection = await OpenAsync(token);
        ActiveWriteConnectionOpened?.Invoke(connection);
        await using var transaction = connection.BeginTransaction(deferred: false);
        await WaitForProgressAnnouncementAsync(token);
        if (await ReadSourceContinuityMarkerAsync(connection, transaction, scope, path, token) != expected
            || await ReadSourceContinuityMarkerAsync(connection, transaction, scope + "-invalidated", path, token) is not null)
            return;
        await StoreWaitingPositionsAsync(connection, transaction, path, token);
        await UpsertSourceContinuityMarkerCoreAsync(connection, transaction,
            new(scope + "-invalidated", path, offset, expected?.Fingerprint ?? "missing", DateTimeOffset.UtcNow), token);
        await CommitWithPositionAsync(() => transaction.CommitAsync(token), null, path);
        MarkHistoryCommitted(false);
    }

    internal async Task<bool> ActiveIdentityMatchesAsync(string scope, string path,
        SourceContinuityMarker? previous, string identity, CancellationToken token)
    {
        if (await GetSourceContinuityMarkerAsync(scope + "-invalidated", path, token) is not null) return false;
        var known = await GetSourceContinuityMarkerAsync(scope + "-active-identity", path, token);
        return known is null || previous is not null && previous.ByteOffset >= known.ByteOffset
            && known.Fingerprint == identity;
    }

    private static async Task VerifyActiveSourceAsync(SqliteConnection connection,
        SqliteTransaction transaction, string path, bool requirePresent, CancellationToken token)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT state FROM source_lifecycle WHERE source_path=$path;";
        AddParameter(command, "$path", path);
        var state = await command.ExecuteScalarAsync(token);
        if (state is not "present" && (requirePresent || state is not null))
            throw new HistoryCandidateChangedException();
    }

    /// <summary>Returns the identity row as it is; the caller stores the new one with its position.</summary>
    private async Task<SourceContinuityMarker?> VerifyActiveIdentityAsync(SqliteConnection connection,
        SqliteTransaction transaction, SourceContinuityMarker marker, SourceContinuityMarker? expected, string identity,
        CancellationToken token)
    {
        if (await ReadSourceContinuityMarkerAsync(connection, transaction,
                marker.Scope + "-invalidated", marker.SourcePath, token) is not null)
            throw new InvalidDataException("invalidated");
        var scope = marker.Scope + "-active-identity";
        var old = await ReadSourceContinuityMarkerAsync(connection, transaction, scope, marker.SourcePath, token);
        if (old is not null && (old.Fingerprint != identity || expected is null || expected.ByteOffset < old.ByteOffset))
            throw new InvalidDataException("invalidated");
        return old;
    }

    internal async Task<(int Exact, long Length)> PublishActiveHistoryAsync(
        HistoryBackfillCheckpoint? expected, SourceContinuityMarker? expectedMarker,
        HistoryByteZeroRootCandidate? candidate, HistoryBackfillCheckpoint checkpoint,
        SourceContinuityMarker marker, ActivePrefixRead source, IReadOnlyList<TokenSampleBatchItem> samples,
        IReadOnlyList<HistoryTokenFingerprint> fingerprints, IReadOnlyList<CodexServiceTierEvent> tiers,
        SessionSnapshot? session, bool discardingOversizedLine, bool isFork, CancellationToken token)
    {
        var verify = await source.VerifyAsync(marker.ByteOffset, marker.Fingerprint, discardingOversizedLine, token);
        await using var connection = await OpenAsync(token);
        ActiveWriteConnectionOpened?.Invoke(connection);
        await EnsureServiceTierSchemaAsync(connection, token);
        await using var transaction = connection.BeginTransaction(deferred: false);
        await WaitForProgressAnnouncementAsync(token);
        var path = marker.SourcePath;
        await VerifyActiveSourceAsync(connection, transaction, path, candidate is not null, token);
        if (await ReadHistoryCheckpointAsync(connection, transaction, path, token) != expected
            || await ReadSourceContinuityMarkerAsync(connection, transaction, marker.Scope, path, token) != expectedMarker)
            throw new HistoryCandidateChangedException();
        var knownIdentity = await VerifyActiveIdentityAsync(connection, transaction, marker, expectedMarker, source.Identity, token);
        if (candidate is not null)
        {
            await StoreWaitingPositionsAsync(connection, transaction, path, token);
            var current = (await AssessHistoryByteZeroRootCoreAsync(connection, transaction, path,
                token, activePrefix: true)).Candidate;
            if (current is null || current.SessionId != candidate.SessionId
                || current.SealedLength < candidate.SealedLength
                || current.SealedLength == candidate.SealedLength
                    && current.CollectorContinuityFingerprint != candidate.CollectorContinuityFingerprint)
                throw new HistoryCandidateChangedException();
        }
        var inserted = await InsertActiveSamplesOnlyAsync(connection, transaction, path, samples, token);
        if (fingerprints.Count > 0)
        {
            if (await IsHistoryFingerprintV10PrimaryAsync(connection, transaction, token))
                await InsertActiveV10DeltaOnlyAsync(connection, transaction, path, fingerprints, token);
            else if (await InsertActiveFingerprintsOnlyAsync(connection, transaction, path, fingerprints, false, token))
                await MarkActiveShadowDirtyAsync(connection, transaction, marker, token);
        }
        var tierChanges = await InsertActiveContextsAsync(connection, transaction, tiers, token);
        if (session is not null && session.LastEventAt != inserted.SkippedAt)
            await UpsertSessionCoreAsync(connection, transaction, session, false, token);
        var identity = marker with { Scope = marker.Scope + "-active-identity", Fingerprint = source.Identity };
        // A baseline waiting for promotion is found by comparing stored positions. And the sweep notes each long line
        // it skips, so it must not come across one that this lane has passed: a step this short cannot hold one.
        // A fork must reconstruct its own matcher before it can replay another line.
        // Keep its checkpoint with the fingerprints needed for that reconstruction.
        var positionWaits = candidate is null && inserted.Pending == 0 && knownIdentity is not null
            && !(isFork && fingerprints.Count > 0)
            && MayWait(expected, checkpoint) && MayWait(expectedMarker, marker)
            && checkpoint.ByteOffset - expected!.ByteOffset <= Volatile.Read(ref _activeLineLimit);
        if (!positionWaits)
        {
            await UpsertSourceContinuityMarkerCoreAsync(connection, transaction, identity, token);
            await UpsertSourceContinuityMarkerCoreAsync(connection, transaction, marker, token);
        }
        var finalLength = verify();
        if (finalLength > checkpoint.FileLength)
            checkpoint = checkpoint with
            {
                State = "paused", CompletedAt = null, FileLength = finalLength,
                PendingReason = checkpoint.PendingReason is "oversized_line" or SharedJsonlReader.OversizedNonTokenLineReason
                    ? checkpoint.PendingReason : candidate is null ? "budget_paused" : "collector_pending"
            };
        checkpoint = checkpoint with { ExactSamples = checkpoint.ExactSamples - inserted.Pending };
        if (!positionWaits) await UpsertHistoryBackfillCheckpointCoreAsync(connection, transaction, checkpoint, token);
        bool usageChanged = inserted.Changed > 0 || tierChanges && tiers.Any(t => t.Model is not null);
        var owner = samples.Count > 0 ? samples[0].Sample.SessionId : tiers.FirstOrDefault()?.SessionId;
        if (owner is not null && (samples.Any(s => s.Sample.SessionId != owner) || tiers.Any(t => t.SessionId != owner)))
            owner = null;
        await CommitWithPositionAsync(() => CommitOverviewAsync(transaction, usageChanged, token, owner),
            candidate is null ? SourceProgressBuffer.History : null, path, positionWaits
                ? [(SourceProgressBuffer.Position, expected!, checkpoint with { NextTokenOrdinal = StoredNextTokenOrdinal(checkpoint) }),
                    (marker.Scope, expectedMarker!, marker), (identity.Scope, knownIdentity!, identity)]
                : []);
        MarkHistoryCommitted(inserted.Changed > 0 || tierChanges);
        if (session is not null && session.LastEventAt != inserted.SkippedAt) MarkRunwayFilterCommitted();
        return (inserted.Exact, finalLength);
    }

    private static async Task<bool> InsertActiveContextsAsync(SqliteConnection connection,
        SqliteTransaction transaction, IReadOnlyList<CodexServiceTierEvent> events, CancellationToken token)
    {
        var changed = false;
        foreach (var item in events)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT OR IGNORE INTO codex_service_tier_events(quality_epoch,session_id,observed_at,service_tier)
                SELECT $epoch,$session,$at,$tier WHERE $tier<>'';
                INSERT OR IGNORE INTO codex_model_events(quality_epoch,session_id,observed_at,model,service_tier)
                SELECT $epoch,$session,$at,$model,$tier WHERE $model IS NOT NULL;
                """;
            AddParameter(command, "$epoch", CurrentQualityEpoch);
            AddParameter(command, "$session", item.SessionId);
            AddParameter(command, "$at", item.ObservedAt.UtcDateTime.ToString("O"));
            AddParameter(command, "$tier", item.ServiceTier);
            AddParameter(command, "$model", item.Model);
            changed |= await command.ExecuteNonQueryAsync(token) > 0;
        }
        return changed;
    }

    // Each branch has its own index seek. NOCASE belongs on the sessions lookup,
    // not token_samples.session_id, whose session/time index uses binary collation.
    internal const string ActiveSampleLookupSql = """
        WITH aliases(id) AS (
            SELECT $session UNION SELECT upper($session) UNION SELECT session_id
            FROM sessions WHERE quality_epoch=$epoch AND provider='codex' AND session_id=$session COLLATE NOCASE
        ), keys(k) AS (SELECT value FROM json_each($keys))
        SELECT event_key,raw_event_key,logical_event_key,token_ordinal,semantic_fingerprint,
            provider,session_id,observed_at,input_tokens,cached_input_tokens,cache_write_input_tokens,
            output_tokens,reasoning_output_tokens,total_tokens,delta_input_tokens,
            delta_cached_input_tokens,delta_cache_write_input_tokens,delta_output_tokens,
            delta_reasoning_output_tokens,delta_total_tokens,is_baseline,quality_epoch
        FROM token_samples
        WHERE rowid IN (
            SELECT rowid FROM token_samples WHERE event_key IN (SELECT k FROM keys)
            UNION ALL
            SELECT rowid FROM token_samples WHERE quality_epoch=$epoch AND provider='codex'
                AND logical_event_key IN (SELECT k FROM keys)
            UNION ALL
            SELECT rowid FROM token_samples WHERE provider='codex' AND session_id IN (SELECT id FROM aliases)
                AND observed_at IN (SELECT value FROM json_each($times))
                AND raw_event_key IN (SELECT k FROM keys)
            UNION ALL
            SELECT rowid FROM token_samples WHERE provider='codex' AND session_id IN (SELECT id FROM aliases)
                AND token_ordinal IN (SELECT value FROM json_each($ordinals))
        );
        """;

    private sealed record ActiveRow(string Key, string? Raw, string? Logical, long? Ordinal,
        string? Fingerprint, string Provider, string Session, DateTimeOffset At, TokenUsage Total,
        TokenUsage? Delta, bool Baseline, int Epoch);

    private static async Task<(int Changed, int Exact, int Pending, DateTimeOffset? SkippedAt)>
        InsertActiveSamplesOnlyAsync(SqliteConnection connection, SqliteTransaction transaction,
            string path, IReadOnlyList<TokenSampleBatchItem> items, CancellationToken token)
    {
        if (items.Count == 0) return default;
        var existing = new Dictionary<string, ActiveRow>(StringComparer.Ordinal);
        void Bind(string? key, ActiveRow row)
        {
            if (key is null) return;
            if (!existing.TryAdd(key, row) && existing[key] != row)
                throw new InvalidDataException("conflict");
        }
        void Index(ActiveRow row)
        {
            Bind(row.Key, row);
            Bind(row.Raw, row);
            Bind(row.Logical, row);
            if (row.Ordinal is >= 0)
                Bind(EventKeyFactory.CreateLogicalToken(row.Provider, row.Session, row.Ordinal.Value), row);
        }

        await using (var lookup = connection.CreateCommand())
        {
            lookup.Transaction = transaction;
            lookup.CommandText = ActiveSampleLookupSql;
            AddParameter(lookup, "$epoch", CurrentQualityEpoch);
            AddParameter(lookup, "$times", System.Text.Json.JsonSerializer.Serialize(
                items.Select(i => i.Sample.Timestamp.UtcDateTime.ToString("O"))));
            AddParameter(lookup, "$keys", System.Text.Json.JsonSerializer.Serialize(items.SelectMany(
                i => new[] { i.Sample.EventKey, i.Sample.LogicalEventKey, GetTokenRowEventKey(i.Sample) })));
            AddParameter(lookup, "$session", items[0].Sample.SessionId);
            AddParameter(lookup, "$ordinals", System.Text.Json.JsonSerializer.Serialize(
                items.Select(i => i.Sample.TokenOrdinal)));
            await using var reader = await lookup.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
                Index(new(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetInt64(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4), reader.GetString(5), reader.GetString(6),
                    DateTimeOffset.Parse(reader.GetString(7)), ReadTokenUsage(reader, 8),
                    reader.IsDBNull(19) ? null : ReadTokenUsage(reader, 14),
                    reader.GetBoolean(20), reader.GetInt32(21)));
        }

        await using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT OR IGNORE INTO token_samples (
                event_key,raw_event_key,logical_event_key,token_ordinal,semantic_fingerprint,provider,
                session_id,observed_at,input_tokens,cached_input_tokens,cache_write_input_tokens,
                output_tokens,reasoning_output_tokens,total_tokens,delta_input_tokens,
                delta_cached_input_tokens,delta_cache_write_input_tokens,delta_output_tokens,
                delta_reasoning_output_tokens,delta_total_tokens,is_baseline,provenance,quality_epoch)
            VALUES ($event_key,$raw_event_key,$logical_event_key,$token_ordinal,$semantic_fingerprint,
                $provider,$session_id,$observed_at,$input_tokens,$cached_input_tokens,
                $cache_write_input_tokens,$output_tokens,$reasoning_output_tokens,$total_tokens,
                $delta_input_tokens,$delta_cached_input_tokens,$delta_cache_write_input_tokens,
                $delta_output_tokens,$delta_reasoning_output_tokens,$delta_total_tokens,
                $is_baseline,$provenance,$quality_epoch);
            """;
        BindSampleParameters(insert, items[0].Sample);
        int changed = 0, exact = 0, pending = 0;
        DateTimeOffset? skipped = null;
        foreach (var item in items)
        {
            var sample = item.Sample;
            var key = GetTokenRowEventKey(sample);
            var hits = new[] { key, sample.EventKey, sample.LogicalEventKey }.OfType<string>()
                .Select(k => existing.GetValueOrDefault(k)).OfType<ActiveRow>().Distinct().ToArray();
            if (hits.Length > 1) throw new InvalidDataException("conflict");
            if (hits.Length == 1)
            {
                var old = hits[0];
                var rawMatches = old.Raw == sample.EventKey || old.Key == sample.EventKey;
                if (old.Epoch != CurrentQualityEpoch || old.Provider != sample.Provider
                    || !string.Equals(old.Session, sample.SessionId, StringComparison.OrdinalIgnoreCase)
                    || old.At != sample.Timestamp || old.Total != sample.Total
                    || old.Logical is not null && old.Logical != sample.LogicalEventKey
                    || old.Ordinal.HasValue && old.Ordinal != sample.TokenOrdinal
                    || (old.Fingerprint is null ? !rawMatches : old.Fingerprint != sample.SemanticFingerprint)
                    || !old.Baseline && old.Delta != sample.Delta)
                    throw new InvalidDataException("conflict");
                if (old.Baseline && !sample.IsBaseline && item.Persist)
                {
                    await using var issue = connection.CreateCommand();
                    issue.Transaction = transaction;
                    issue.CommandText = """
                        INSERT OR IGNORE INTO history_backfill_issues
                            (source_path,byte_offset,kind,message,observed_at,quality_epoch,replay_contract_version)
                        VALUES ($path,$offset,'pending_baseline_promotion',$key,$now,$epoch,$contract);
                        """;
                    AddParameter(issue, "$path", path);
                    AddParameter(issue, "$offset", item.LineEnd);
                    AddParameter(issue, "$key", old.Key);
                    AddParameter(issue, "$now", DateTime.UtcNow.ToString("O"));
                    AddParameter(issue, "$epoch", CurrentQualityEpoch);
                    AddParameter(issue, "$contract", CurrentHistoryReplayContract);
                    if (await issue.ExecuteNonQueryAsync(token) != 1)
                        throw new InvalidDataException("conflict");
                    pending++;
                    skipped = sample.Timestamp;
                }
                continue;
            }
            if (!item.Persist) continue;
            SetTokenSampleParameters(insert, sample);
            // The immediate transaction already read all matching keys. Any remaining
            // IGNORE is an unproved constraint failure, not an accepted duplicate.
            if (await insert.ExecuteNonQueryAsync(token) != 1) throw new InvalidDataException("conflict");
            Index(new(key, sample.EventKey, sample.LogicalEventKey, sample.TokenOrdinal,
                sample.SemanticFingerprint, sample.Provider, sample.SessionId, sample.Timestamp,
                sample.Total, sample.Delta, sample.IsBaseline, CurrentQualityEpoch));
            changed++;
            if (!sample.IsBaseline) exact++;
        }
        return (changed, exact, pending, skipped);
    }

    private static async Task InsertActiveV10DeltaOnlyAsync(SqliteConnection connection,
        SqliteTransaction transaction, string path, IReadOnlyList<HistoryTokenFingerprint> rows,
        CancellationToken token)
    {
        await using var source = connection.CreateCommand();
        source.Transaction = transaction;
        source.CommandText = """
            INSERT OR IGNORE INTO history_fingerprint_v10_sources
                (quality_epoch,replay_contract_version,source_path,state,active_generation,
                 fingerprint_count,compressed_bytes,updated_at)
            VALUES ($epoch,$contract,$path,'dirty',0,0,0,CURRENT_TIMESTAMP);
            SELECT 1 FROM history_fingerprint_v10_sources
            WHERE quality_epoch=$epoch AND replay_contract_version=$contract AND source_path=$path;
            """;
        AddParameter(source, "$epoch", CurrentQualityEpoch);
        AddParameter(source, "$contract", CurrentHistoryReplayContract);
        AddParameter(source, "$path", path);
        if (await source.ExecuteScalarAsync(token) is null) throw new InvalidDataException("conflict");
        var known = (await LoadHistoryFingerprintV10CoreAsync(connection, transaction, path,
            allowDirty: true, token)).ToDictionary(f => f.TokenOrdinal);
        var missing = new List<HistoryTokenFingerprint>();
        foreach (var row in rows)
        {
            if (!known.TryGetValue(row.TokenOrdinal, out var prior)) missing.Add(row);
            else if (prior != row) throw new InvalidDataException("conflict");
        }
        await InsertActiveFingerprintsOnlyAsync(connection, transaction, path, missing, true, token);
    }

    private static async Task<bool> InsertActiveFingerprintsOnlyAsync(SqliteConnection connection,
        SqliteTransaction transaction, string path, IReadOnlyList<HistoryTokenFingerprint> rows,
        bool primary, CancellationToken token)
    {
        if (rows.Count == 0) return false;
        var appended = false;
        var table = primary ? "history_fingerprint_v10_delta" : "history_token_fingerprints";
        const string fields = """
            token_ordinal,input_tokens,cached_input_tokens,cache_write_input_tokens,
            output_tokens,reasoning_output_tokens,total_tokens,last_input_tokens,
            last_cached_input_tokens,last_cache_write_input_tokens,last_output_tokens,
            last_reasoning_output_tokens,last_total_tokens,context_window
            """;
        await using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = $"""
            INSERT OR IGNORE INTO {table} (quality_epoch,replay_contract_version,source_path,{fields})
            VALUES ($epoch,$contract,$path,$ordinal,$input_tokens,$cached_input_tokens,
                $cache_write_input_tokens,$output_tokens,$reasoning_output_tokens,$total_tokens,
                $last_input_tokens,$last_cached_input_tokens,$last_cache_write_input_tokens,
                $last_output_tokens,$last_reasoning_output_tokens,$last_total_tokens,$window);
            """;
        await using var check = connection.CreateCommand();
        check.Transaction = transaction;
        check.CommandText = $"""
            SELECT {fields} FROM {table} WHERE quality_epoch=$epoch AND replay_contract_version=$contract
                AND source_path=$path AND token_ordinal=$ordinal;
            """;
        foreach (var command in new[] { insert, check })
        {
            AddParameter(command, "$epoch", CurrentQualityEpoch);
            AddParameter(command, "$contract", CurrentHistoryReplayContract);
            AddParameter(command, "$path", path);
            AddParameter(command, "$ordinal", rows[0].TokenOrdinal);
        }
        AddTokenUsageParameters(insert, rows[0].Total, "");
        AddTokenUsageParameters(insert, rows[0].Last, "last_");
        AddParameter(insert, "$window", rows[0].ContextWindow);
        foreach (var row in rows)
        {
            insert.Parameters["$ordinal"].Value = row.TokenOrdinal;
            SetTokenUsageParameterValues(insert, row.Total, "");
            SetTokenUsageParameterValues(insert, row.Last, "last_");
            insert.Parameters["$window"].Value = (object?)row.ContextWindow ?? DBNull.Value;
            if (await insert.ExecuteNonQueryAsync(token) == 1)
            {
                appended = true;
                continue;
            }
            check.Parameters["$ordinal"].Value = row.TokenOrdinal;
            await using var reader = await check.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token) || ReadHistoryFingerprintRow(reader, path) != row)
                throw new InvalidDataException("conflict");
        }
        return appended;
    }
}
