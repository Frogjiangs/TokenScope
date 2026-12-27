using Microsoft.Data.Sqlite;
using TokenScope.Core.Contracts;
using TokenScope.Core.Domain;

namespace TokenScope.Core.Storage;

public sealed partial class TelemetryRepository
{
    private static async Task InitializeCanonicalMeteringSchemaAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            CREATE TABLE IF NOT EXISTS source_observations (
                quality_epoch INTEGER NOT NULL
                    CHECK (quality_epoch >= {CanonicalMeteringContract.ShadowQualityEpoch}),
                observation_id TEXT NOT NULL
                    CHECK (TRIM(observation_id) <> ''),
                source_instance_id TEXT NOT NULL
                    CHECK (TRIM(source_instance_id) <> ''),
                source_kind TEXT NOT NULL
                    CHECK (TRIM(source_kind) <> ''),
                source_locator_hash TEXT NOT NULL
                    CHECK (
                        LENGTH(source_locator_hash) = 64
                        AND source_locator_hash NOT GLOB '*[^0-9A-Fa-f]*'
                    ),
                source_generation INTEGER NOT NULL
                    CHECK (source_generation >= 0),
                source_position TEXT NOT NULL
                    CHECK (TRIM(source_position) <> ''),
                observed_at TEXT NOT NULL
                    CHECK (TRIM(observed_at) <> ''),
                event_time TEXT,
                source_schema_id TEXT NOT NULL
                    CHECK (TRIM(source_schema_id) <> ''),
                parser_contract_id TEXT NOT NULL
                    CHECK (TRIM(parser_contract_id) <> ''),
                payload_fingerprint TEXT NOT NULL
                    CHECK (
                        LENGTH(payload_fingerprint) = 64
                        AND payload_fingerprint NOT GLOB '*[^0-9A-Fa-f]*'
                    ),
                representation_kind TEXT NOT NULL
                    CHECK (representation_kind IN (
                        'detailed_token_event',
                        'cumulative_snapshot',
                        'summary',
                        'live_notification',
                        'otel_delivery',
                        'archived_copy'
                    )),
                collection_run_id TEXT NOT NULL
                    CHECK (TRIM(collection_run_id) <> ''),
                parse_status TEXT NOT NULL
                    CHECK (parse_status IN (
                        'parsed',
                        'unsupported_schema',
                        'critical_drift',
                        'unparseable',
                        'ignored_non_token'
                    )),
                PRIMARY KEY (quality_epoch, observation_id),
                UNIQUE (
                    quality_epoch,
                    source_instance_id,
                    source_generation,
                    source_position
                ),
                FOREIGN KEY (quality_epoch)
                    REFERENCES accounting_quality_epochs(epoch)
            );

            CREATE TABLE IF NOT EXISTS canonical_token_events (
                quality_epoch INTEGER NOT NULL
                    CHECK (quality_epoch >= {CanonicalMeteringContract.ShadowQualityEpoch}),
                accounting_contract_id TEXT NOT NULL
                    CHECK (TRIM(accounting_contract_id) <> ''),
                canonical_event_id TEXT NOT NULL
                    CHECK (
                        TRIM(canonical_event_id) <> ''
                        AND INSTR(
                            canonical_event_id,
                            accounting_contract_id || ':'
                        ) = 1
                    ),
                provider TEXT NOT NULL
                    CHECK (TRIM(provider) <> ''),
                owner_thread_id TEXT,
                event_time TEXT,
                delta_input_tokens INTEGER
                    CHECK (delta_input_tokens IS NULL OR delta_input_tokens >= 0),
                delta_cached_input_tokens INTEGER
                    CHECK (
                        delta_cached_input_tokens IS NULL
                        OR delta_cached_input_tokens >= 0
                    ),
                delta_cache_write_input_tokens INTEGER
                    CHECK (
                        delta_cache_write_input_tokens IS NULL
                        OR delta_cache_write_input_tokens >= 0
                    ),
                delta_output_tokens INTEGER
                    CHECK (delta_output_tokens IS NULL OR delta_output_tokens >= 0),
                delta_reasoning_output_tokens INTEGER
                    CHECK (
                        delta_reasoning_output_tokens IS NULL
                        OR delta_reasoning_output_tokens >= 0
                    ),
                delta_total_tokens INTEGER
                    CHECK (delta_total_tokens IS NULL OR delta_total_tokens >= 0),
                exactness TEXT NOT NULL
                    CHECK (exactness IN ('exact', 'estimated', 'unknown')),
                completeness TEXT NOT NULL
                    CHECK (completeness IN ('complete', 'partial', 'unknown')),
                status TEXT NOT NULL
                    CHECK (status IN (
                        'staged',
                        'counted',
                        'quarantined_conflict',
                        'partial',
                        'superseded'
                    )),
                semantic_fingerprint TEXT,
                CHECK (
                    semantic_fingerprint IS NULL
                    OR (
                        LENGTH(semantic_fingerprint) = 64
                        AND semantic_fingerprint NOT GLOB '*[^0-9A-Fa-f]*'
                    )
                ),
                CHECK (
                    exactness <> 'exact'
                    OR (
                        TRIM(COALESCE(semantic_fingerprint, '')) <> ''
                        AND delta_input_tokens IS NOT NULL
                        AND delta_cached_input_tokens IS NOT NULL
                        AND delta_cache_write_input_tokens IS NOT NULL
                        AND delta_output_tokens IS NOT NULL
                        AND delta_reasoning_output_tokens IS NOT NULL
                        AND delta_total_tokens IS NOT NULL
                    )
                ),
                CHECK (
                    status <> 'counted'
                    OR (
                        TRIM(COALESCE(owner_thread_id, '')) <> ''
                        AND exactness = 'exact'
                        AND completeness = 'complete'
                    )
                ),
                CHECK (
                    quality_epoch <> {CanonicalMeteringContract.ShadowQualityEpoch}
                    OR accounting_contract_id = '{CanonicalMeteringContract.ContractId}'
                ),
                PRIMARY KEY (
                    quality_epoch,
                    accounting_contract_id,
                    canonical_event_id
                ),
                FOREIGN KEY (quality_epoch)
                    REFERENCES accounting_quality_epochs(epoch)
            );

            CREATE TABLE IF NOT EXISTS event_evidence (
                quality_epoch INTEGER NOT NULL,
                accounting_contract_id TEXT NOT NULL,
                canonical_event_id TEXT NOT NULL,
                observation_id TEXT NOT NULL,
                relation TEXT NOT NULL
                    CHECK (relation IN (
                        'primary_evidence',
                        'corroborates',
                        'summarizes',
                        'duplicates',
                        'conflicts',
                        'supersedes'
                    )),
                authority TEXT NOT NULL
                    CHECK (authority IN (
                        'official_api',
                        'official_local_store',
                        'otel',
                        'derived',
                        'manual'
                    )),
                selection_reason TEXT NOT NULL
                    CHECK (
                        LENGTH(selection_reason) BETWEEN 1 AND 128
                        AND selection_reason NOT GLOB '*[^a-z0-9_.:-]*'
                    ),
                conflict_code TEXT,
                CHECK (
                    conflict_code IS NULL
                    OR (
                        LENGTH(conflict_code) BETWEEN 1 AND 128
                        AND conflict_code NOT GLOB '*[^a-z0-9_.:-]*'
                    )
                ),
                CHECK (
                    relation <> 'conflicts' OR conflict_code IS NOT NULL
                ),
                PRIMARY KEY (
                    quality_epoch,
                    accounting_contract_id,
                    canonical_event_id,
                    observation_id
                ),
                FOREIGN KEY (
                    quality_epoch,
                    accounting_contract_id,
                    canonical_event_id
                ) REFERENCES canonical_token_events(
                    quality_epoch,
                    accounting_contract_id,
                    canonical_event_id
                ),
                FOREIGN KEY (quality_epoch, observation_id)
                    REFERENCES source_observations(quality_epoch, observation_id)
            );

            CREATE UNIQUE INDEX IF NOT EXISTS
                ux_event_evidence_one_primary_per_event
                ON event_evidence(
                    quality_epoch,
                    accounting_contract_id,
                    canonical_event_id
                )
                WHERE relation = 'primary_evidence';
            CREATE UNIQUE INDEX IF NOT EXISTS
                ux_event_evidence_one_primary_per_observation
                ON event_evidence(quality_epoch, observation_id)
                WHERE relation = 'primary_evidence';
            CREATE INDEX IF NOT EXISTS ix_source_observations_collection
                ON source_observations(
                    quality_epoch,
                    collection_run_id,
                    observed_at
                );
            CREATE INDEX IF NOT EXISTS ix_canonical_token_events_owner_time
                ON canonical_token_events(
                    quality_epoch,
                    accounting_contract_id,
                    owner_thread_id,
                    event_time
                );

            CREATE TRIGGER IF NOT EXISTS source_observations_identity_conflict_bi
            BEFORE INSERT ON source_observations
            WHEN EXISTS (
                SELECT 1
                FROM source_observations AS existing
                WHERE existing.quality_epoch = NEW.quality_epoch
                  AND existing.observation_id = NEW.observation_id
                  AND (
                      existing.source_instance_id IS NOT NEW.source_instance_id
                      OR existing.source_kind IS NOT NEW.source_kind
                      OR existing.source_locator_hash IS NOT NEW.source_locator_hash
                      OR existing.source_generation IS NOT NEW.source_generation
                      OR existing.source_position IS NOT NEW.source_position
                      OR existing.event_time IS NOT NEW.event_time
                      OR existing.source_schema_id IS NOT NEW.source_schema_id
                      OR existing.parser_contract_id IS NOT NEW.parser_contract_id
                      OR existing.payload_fingerprint IS NOT NEW.payload_fingerprint
                      OR existing.representation_kind IS NOT NEW.representation_kind
                      OR existing.parse_status IS NOT NEW.parse_status
                  )
            )
            BEGIN
                SELECT RAISE(ABORT, 'source_observation_identity_conflict');
            END;

            CREATE TRIGGER IF NOT EXISTS source_observations_immutable_bu
            BEFORE UPDATE ON source_observations
            BEGIN
                SELECT RAISE(ABORT, 'source_observations_are_immutable');
            END;
            CREATE TRIGGER IF NOT EXISTS source_observations_immutable_bd
            BEFORE DELETE ON source_observations
            BEGIN
                SELECT RAISE(ABORT, 'source_observations_are_immutable');
            END;

            CREATE TRIGGER IF NOT EXISTS canonical_token_events_contract_bi
            BEFORE INSERT ON canonical_token_events
            WHEN NOT EXISTS (
                SELECT 1
                FROM accounting_quality_epochs AS epochs
                WHERE epochs.epoch = NEW.quality_epoch
                  AND epochs.contract = NEW.accounting_contract_id
            )
            BEGIN
                SELECT RAISE(ABORT, 'canonical_accounting_contract_mismatch');
            END;

            CREATE TRIGGER IF NOT EXISTS canonical_token_events_identity_conflict_bi
            BEFORE INSERT ON canonical_token_events
            WHEN EXISTS (
                SELECT 1
                FROM canonical_token_events AS existing
                WHERE existing.quality_epoch = NEW.quality_epoch
                  AND existing.accounting_contract_id = NEW.accounting_contract_id
                  AND existing.canonical_event_id = NEW.canonical_event_id
                  AND (
                      existing.provider IS NOT NEW.provider
                      OR existing.owner_thread_id IS NOT NEW.owner_thread_id
                      OR existing.event_time IS NOT NEW.event_time
                      OR existing.delta_input_tokens IS NOT NEW.delta_input_tokens
                      OR existing.delta_cached_input_tokens
                          IS NOT NEW.delta_cached_input_tokens
                      OR existing.delta_cache_write_input_tokens
                          IS NOT NEW.delta_cache_write_input_tokens
                      OR existing.delta_output_tokens IS NOT NEW.delta_output_tokens
                      OR existing.delta_reasoning_output_tokens
                          IS NOT NEW.delta_reasoning_output_tokens
                      OR existing.delta_total_tokens IS NOT NEW.delta_total_tokens
                      OR existing.exactness IS NOT NEW.exactness
                      OR existing.completeness IS NOT NEW.completeness
                      OR existing.semantic_fingerprint
                          IS NOT NEW.semantic_fingerprint
                  )
            )
            BEGIN
                SELECT RAISE(ABORT, 'canonical_event_identity_conflict');
            END;

            CREATE TRIGGER IF NOT EXISTS canonical_token_events_stage_first_bi
            BEFORE INSERT ON canonical_token_events
            WHEN NEW.status = 'counted'
            BEGIN
                SELECT RAISE(ABORT, 'canonical_event_must_be_staged_before_counting');
            END;

            CREATE TRIGGER IF NOT EXISTS canonical_token_events_immutable_fields_bu
            BEFORE UPDATE OF
                quality_epoch,
                accounting_contract_id,
                canonical_event_id,
                provider,
                owner_thread_id,
                event_time,
                delta_input_tokens,
                delta_cached_input_tokens,
                delta_cache_write_input_tokens,
                delta_output_tokens,
                delta_reasoning_output_tokens,
                delta_total_tokens,
                exactness,
                completeness,
                semantic_fingerprint
            ON canonical_token_events
            BEGIN
                SELECT RAISE(ABORT, 'canonical_event_facts_are_immutable');
            END;

            CREATE TRIGGER IF NOT EXISTS canonical_token_events_status_transition_bu
            BEFORE UPDATE OF status ON canonical_token_events
            WHEN NOT (
                OLD.status = NEW.status
                OR (
                    OLD.status = 'staged'
                    AND NEW.status IN (
                        'counted',
                        'partial',
                        'quarantined_conflict',
                        'superseded'
                    )
                )
                OR (
                    OLD.status = 'counted'
                    AND NEW.status = 'superseded'
                )
                OR (
                    OLD.status = 'partial'
                    AND NEW.status IN ('quarantined_conflict', 'superseded')
                )
                OR (
                    OLD.status = 'quarantined_conflict'
                    AND NEW.status = 'superseded'
                )
            )
            BEGIN
                SELECT RAISE(ABORT, 'invalid_canonical_event_status_transition');
            END;

            CREATE TRIGGER IF NOT EXISTS canonical_token_events_primary_required_bu
            BEFORE UPDATE OF status ON canonical_token_events
            WHEN NEW.status = 'counted'
              AND NOT EXISTS (
                  SELECT 1
                  FROM event_evidence AS evidence
                  WHERE evidence.quality_epoch = NEW.quality_epoch
                    AND evidence.accounting_contract_id =
                        NEW.accounting_contract_id
                    AND evidence.canonical_event_id = NEW.canonical_event_id
                    AND evidence.relation = 'primary_evidence'
              )
            BEGIN
                SELECT RAISE(ABORT, 'counted_event_requires_primary_evidence');
            END;

            CREATE TRIGGER IF NOT EXISTS canonical_token_events_immutable_bd
            BEFORE DELETE ON canonical_token_events
            BEGIN
                SELECT RAISE(ABORT, 'canonical_events_are_immutable');
            END;

            CREATE TRIGGER IF NOT EXISTS event_evidence_primary_kind_bi
            BEFORE INSERT ON event_evidence
            WHEN NEW.relation = 'primary_evidence'
              AND (
                  NEW.authority <> 'official_local_store'
                  OR NOT EXISTS (
                  SELECT 1
                  FROM source_observations AS observations
                  WHERE observations.quality_epoch = NEW.quality_epoch
                    AND observations.observation_id = NEW.observation_id
                    AND observations.parse_status = 'parsed'
                    AND observations.representation_kind IN (
                        'detailed_token_event',
                        'archived_copy'
                    )
                  )
              )
            BEGIN
                SELECT RAISE(ABORT, 'representation_cannot_be_primary_evidence');
            END;

            CREATE TRIGGER IF NOT EXISTS event_evidence_identity_conflict_bi
            BEFORE INSERT ON event_evidence
            WHEN EXISTS (
                SELECT 1
                FROM event_evidence AS existing
                WHERE existing.quality_epoch = NEW.quality_epoch
                  AND existing.accounting_contract_id =
                      NEW.accounting_contract_id
                  AND existing.canonical_event_id = NEW.canonical_event_id
                  AND existing.observation_id = NEW.observation_id
                  AND (
                      existing.relation IS NOT NEW.relation
                      OR existing.authority IS NOT NEW.authority
                      OR existing.selection_reason IS NOT NEW.selection_reason
                      OR existing.conflict_code IS NOT NEW.conflict_code
                  )
            )
            BEGIN
                SELECT RAISE(ABORT, 'event_evidence_identity_conflict');
            END;

            CREATE TRIGGER IF NOT EXISTS event_evidence_immutable_bu
            BEFORE UPDATE ON event_evidence
            BEGIN
                SELECT RAISE(ABORT, 'event_evidence_is_immutable');
            END;
            CREATE TRIGGER IF NOT EXISTS event_evidence_immutable_bd
            BEFORE DELETE ON event_evidence
            BEGIN
                SELECT RAISE(ABORT, 'event_evidence_is_immutable');
            END;

            INSERT OR IGNORE INTO accounting_quality_epochs (
                epoch,
                contract,
                activated_at,
                app_version,
                notes
            ) VALUES (
                {CanonicalMeteringContract.ShadowQualityEpoch},
                '{CanonicalMeteringContract.ContractId}',
                NULL,
                NULL,
                'Shadow-only canonical observation/event/evidence contract; not active for product accounting.'
            );

            DROP VIEW IF EXISTS canonical_exact_token_events;
            CREATE VIEW canonical_exact_token_events AS
            SELECT events.*
            FROM canonical_token_events AS events
            WHERE events.status = 'counted'
              AND events.exactness = 'exact'
              AND events.completeness = 'complete'
              AND events.delta_input_tokens IS NOT NULL
              AND events.delta_cached_input_tokens IS NOT NULL
              AND events.delta_cache_write_input_tokens IS NOT NULL
              AND events.delta_output_tokens IS NOT NULL
              AND events.delta_reasoning_output_tokens IS NOT NULL
              AND events.delta_total_tokens IS NOT NULL
              AND EXISTS (
                  SELECT 1
                  FROM event_evidence AS evidence
                  WHERE evidence.quality_epoch = events.quality_epoch
                    AND evidence.accounting_contract_id =
                        events.accounting_contract_id
                    AND evidence.canonical_event_id =
                        events.canonical_event_id
                    AND evidence.relation = 'primary_evidence'
              );
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<CanonicalMeteringWriteOutcome> StoreCanonicalSourceObservationAsync(
        CanonicalSourceObservation observation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(observation);
        await using var connection = await OpenAsync(cancellationToken);
        return await StoreCanonicalSourceObservationCoreAsync(
            connection,
            transaction: null,
            observation,
            cancellationToken);
    }

    public async Task<CanonicalMeteringWriteOutcome> StoreCanonicalTokenEventAsync(
        CanonicalTokenEvent tokenEvent,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tokenEvent);
        if (tokenEvent.Status == CanonicalTokenEventStatus.Counted)
        {
            throw new ArgumentException(
                "Canonical events must be stored as staged facts and explicitly published after primary evidence is attached.",
                nameof(tokenEvent));
        }

        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO canonical_token_events (
                quality_epoch,
                accounting_contract_id,
                canonical_event_id,
                provider,
                owner_thread_id,
                event_time,
                delta_input_tokens,
                delta_cached_input_tokens,
                delta_cache_write_input_tokens,
                delta_output_tokens,
                delta_reasoning_output_tokens,
                delta_total_tokens,
                exactness,
                completeness,
                status,
                semantic_fingerprint
            ) VALUES (
                $quality_epoch,
                $accounting_contract_id,
                $canonical_event_id,
                $provider,
                $owner_thread_id,
                $event_time,
                $delta_input_tokens,
                $delta_cached_input_tokens,
                $delta_cache_write_input_tokens,
                $delta_output_tokens,
                $delta_reasoning_output_tokens,
                $delta_total_tokens,
                $exactness,
                $completeness,
                $status,
                $semantic_fingerprint
            )
            ON CONFLICT(
                quality_epoch,
                accounting_contract_id,
                canonical_event_id
            ) DO NOTHING;
            """;
        AddParameter(command, "$quality_epoch", tokenEvent.QualityEpoch);
        AddParameter(command, "$accounting_contract_id", tokenEvent.AccountingContractId);
        AddParameter(command, "$canonical_event_id", tokenEvent.CanonicalEventId);
        AddParameter(command, "$provider", tokenEvent.Provider);
        AddParameter(command, "$owner_thread_id", tokenEvent.OwnerThreadId);
        AddParameter(command, "$event_time", ToStorageTime(tokenEvent.EventTime));
        AddParameter(command, "$delta_input_tokens", tokenEvent.DeltaInputTokens);
        AddParameter(
            command,
            "$delta_cached_input_tokens",
            tokenEvent.DeltaCachedInputTokens);
        AddParameter(
            command,
            "$delta_cache_write_input_tokens",
            tokenEvent.DeltaCacheWriteInputTokens);
        AddParameter(command, "$delta_output_tokens", tokenEvent.DeltaOutputTokens);
        AddParameter(
            command,
            "$delta_reasoning_output_tokens",
            tokenEvent.DeltaReasoningOutputTokens);
        AddParameter(command, "$delta_total_tokens", tokenEvent.DeltaTotalTokens);
        AddParameter(command, "$exactness", ToStorageValue(tokenEvent.Exactness));
        AddParameter(command, "$completeness", ToStorageValue(tokenEvent.Completeness));
        AddParameter(command, "$status", ToStorageValue(tokenEvent.Status));
        AddParameter(
            command,
            "$semantic_fingerprint",
            tokenEvent.SemanticFingerprint);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1
            ? CanonicalMeteringWriteOutcome.Applied
            : CanonicalMeteringWriteOutcome.Duplicate;
    }

    public async Task<CanonicalMeteringWriteOutcome> AttachCanonicalEventEvidenceAsync(
        CanonicalEventEvidence evidence,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO event_evidence (
                quality_epoch,
                accounting_contract_id,
                canonical_event_id,
                observation_id,
                relation,
                authority,
                selection_reason,
                conflict_code
            ) VALUES (
                $quality_epoch,
                $accounting_contract_id,
                $canonical_event_id,
                $observation_id,
                $relation,
                $authority,
                $selection_reason,
                $conflict_code
            )
            ON CONFLICT(
                quality_epoch,
                accounting_contract_id,
                canonical_event_id,
                observation_id
            ) DO NOTHING;
            """;
        AddParameter(command, "$quality_epoch", evidence.QualityEpoch);
        AddParameter(command, "$accounting_contract_id", evidence.AccountingContractId);
        AddParameter(command, "$canonical_event_id", evidence.CanonicalEventId);
        AddParameter(command, "$observation_id", evidence.ObservationId);
        AddParameter(command, "$relation", ToStorageValue(evidence.Relation));
        AddParameter(command, "$authority", ToStorageValue(evidence.Authority));
        AddParameter(command, "$selection_reason", evidence.SelectionReason);
        AddParameter(command, "$conflict_code", evidence.ConflictCode);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1
            ? CanonicalMeteringWriteOutcome.Applied
            : CanonicalMeteringWriteOutcome.Duplicate;
    }

    public async Task<CanonicalMeteringWriteOutcome> PublishCanonicalTokenEventAsync(
        int qualityEpoch,
        string accountingContractId,
        string canonicalEventId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            UPDATE canonical_token_events
            SET status = 'counted'
            WHERE quality_epoch = $quality_epoch
              AND accounting_contract_id = $accounting_contract_id
              AND canonical_event_id = $canonical_event_id
              AND status = 'staged';
            """;
        AddParameter(command, "$quality_epoch", qualityEpoch);
        AddParameter(command, "$accounting_contract_id", accountingContractId);
        AddParameter(command, "$canonical_event_id", canonicalEventId);
        if (await command.ExecuteNonQueryAsync(cancellationToken) == 1)
        {
            return CanonicalMeteringWriteOutcome.Applied;
        }

        await using var existing = connection.CreateCommand();
        existing.CommandText =
            """
            SELECT COUNT(*)
            FROM canonical_token_events
            WHERE quality_epoch = $quality_epoch
              AND accounting_contract_id = $accounting_contract_id
              AND canonical_event_id = $canonical_event_id
              AND status = 'counted';
            """;
        AddParameter(existing, "$quality_epoch", qualityEpoch);
        AddParameter(existing, "$accounting_contract_id", accountingContractId);
        AddParameter(existing, "$canonical_event_id", canonicalEventId);
        if (Convert.ToInt64(await existing.ExecuteScalarAsync(cancellationToken)) == 1)
        {
            return CanonicalMeteringWriteOutcome.Duplicate;
        }

        throw new InvalidOperationException(
            "The canonical event was not staged or could not be published.");
    }

    public async Task<CanonicalMeteringContractStatus>
        GetCanonicalMeteringContractStatusAsync(
            CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT
                (SELECT user_version FROM pragma_user_version),
                (SELECT CASE WHEN activated_at IS NULL THEN 0 ELSE 1 END
                 FROM accounting_quality_epochs
                 WHERE epoch = $quality_epoch),
                (SELECT COUNT(*) FROM source_observations
                 WHERE quality_epoch = $quality_epoch),
                (SELECT COUNT(*) FROM canonical_token_events
                 WHERE quality_epoch = $quality_epoch),
                (SELECT COUNT(*) FROM canonical_exact_token_events
                 WHERE quality_epoch = $quality_epoch),
                (SELECT COUNT(*) FROM event_evidence
                 WHERE quality_epoch = $quality_epoch);
            """;
        AddParameter(
            command,
            "$quality_epoch",
            CanonicalMeteringContract.ShadowQualityEpoch);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new InvalidOperationException(
                "The canonical metering contract status could not be read.");
        }

        return new CanonicalMeteringContractStatus(
            SchemaVersion: reader.GetInt32(0),
            ShadowQualityEpoch: CanonicalMeteringContract.ShadowQualityEpoch,
            ShadowEpochActivated: reader.GetInt32(1) != 0,
            ObservationCount: reader.GetInt64(2),
            EventCount: reader.GetInt64(3),
            ExactCountedEventCount: reader.GetInt64(4),
            EvidenceCount: reader.GetInt64(5));
    }

    private static string? ToStorageTime(DateTimeOffset? value)
    {
        return value?.UtcDateTime.ToString("O");
    }

    private static string ToStorageValue(SourceRepresentationKind value) =>
        value switch
        {
            SourceRepresentationKind.DetailedTokenEvent => "detailed_token_event",
            SourceRepresentationKind.CumulativeSnapshot => "cumulative_snapshot",
            SourceRepresentationKind.Summary => "summary",
            SourceRepresentationKind.LiveNotification => "live_notification",
            SourceRepresentationKind.OtelDelivery => "otel_delivery",
            SourceRepresentationKind.ArchivedCopy => "archived_copy",
            _ => throw new ArgumentOutOfRangeException(nameof(value), value, null)
        };

    private static string ToStorageValue(SourceObservationParseStatus value) =>
        value switch
        {
            SourceObservationParseStatus.Parsed => "parsed",
            SourceObservationParseStatus.UnsupportedSchema => "unsupported_schema",
            SourceObservationParseStatus.CriticalDrift => "critical_drift",
            SourceObservationParseStatus.Unparseable => "unparseable",
            SourceObservationParseStatus.IgnoredNonToken => "ignored_non_token",
            _ => throw new ArgumentOutOfRangeException(nameof(value), value, null)
        };

    private static string ToStorageValue(CanonicalTokenExactness value) =>
        value switch
        {
            CanonicalTokenExactness.Exact => "exact",
            CanonicalTokenExactness.Estimated => "estimated",
            CanonicalTokenExactness.Unknown => "unknown",
            _ => throw new ArgumentOutOfRangeException(nameof(value), value, null)
        };

    private static string ToStorageValue(CanonicalTokenCompleteness value) =>
        value switch
        {
            CanonicalTokenCompleteness.Complete => "complete",
            CanonicalTokenCompleteness.Partial => "partial",
            CanonicalTokenCompleteness.Unknown => "unknown",
            _ => throw new ArgumentOutOfRangeException(nameof(value), value, null)
        };

    private static string ToStorageValue(CanonicalTokenEventStatus value) =>
        value switch
        {
            CanonicalTokenEventStatus.Staged => "staged",
            CanonicalTokenEventStatus.Counted => "counted",
            CanonicalTokenEventStatus.QuarantinedConflict =>
                "quarantined_conflict",
            CanonicalTokenEventStatus.Partial => "partial",
            CanonicalTokenEventStatus.Superseded => "superseded",
            _ => throw new ArgumentOutOfRangeException(nameof(value), value, null)
        };

    private static string ToStorageValue(EventEvidenceRelation value) =>
        value switch
        {
            EventEvidenceRelation.PrimaryEvidence => "primary_evidence",
            EventEvidenceRelation.Corroborates => "corroborates",
            EventEvidenceRelation.Summarizes => "summarizes",
            EventEvidenceRelation.Duplicates => "duplicates",
            EventEvidenceRelation.Conflicts => "conflicts",
            EventEvidenceRelation.Supersedes => "supersedes",
            _ => throw new ArgumentOutOfRangeException(nameof(value), value, null)
        };

    private static string ToStorageValue(EventEvidenceAuthority value) =>
        value switch
        {
            EventEvidenceAuthority.OfficialApi => "official_api",
            EventEvidenceAuthority.OfficialLocalStore => "official_local_store",
            EventEvidenceAuthority.Otel => "otel",
            EventEvidenceAuthority.Derived => "derived",
            EventEvidenceAuthority.Manual => "manual",
            _ => throw new ArgumentOutOfRangeException(nameof(value), value, null)
        };
}
