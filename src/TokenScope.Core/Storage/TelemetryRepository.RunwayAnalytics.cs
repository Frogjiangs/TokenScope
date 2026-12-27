using TokenScope.Core.Domain;

namespace TokenScope.Core.Storage;

public sealed partial class TelemetryRepository
{
    // The filtered burn and context projection has inputs beyond the quota
    // meter. Diagnostic notifications alone have no effect on these inputs.
    private long _runwayFilterRevision;
    internal long RunwayFilterRevision => Interlocked.Read(ref _runwayFilterRevision);
    private void MarkRunwayFilterCommitted() => Interlocked.Increment(ref _runwayFilterRevision);

    public const int MaximumRunwayObservationCount = 720;
    private const double RunwayResetToleranceMinutes = 5;

    public async Task<IReadOnlyList<QuotaRunwayObservation>>
        GetQuotaRunwayObservationsAsync(
            DateTimeOffset since,
            int limit = MaximumRunwayObservationCount,
            CancellationToken cancellationToken = default)
    {
        limit = Math.Clamp(limit, 2, MaximumRunwayObservationCount);
        await using var connection = await OpenAsync(cancellationToken);
        await using var leadCommand = connection.CreateCommand();
        leadCommand.CommandText =
            $"""
            SELECT
                window_name,
                resets_at,
                source,
                series_key
            FROM ({BuildQuotaSeriesRowsSql()})
            WHERE provider = 'codex'
              AND quality_epoch = $quality_epoch
              AND observed_at >= $since
            ORDER BY
                CASE WHEN source = 'codex_app_server_v2'
                           AND provenance = 'OfficialLive' THEN 0 ELSE 1 END,
                CASE lower(trim(window_name))
                    WHEN 'primary' THEN 0
                    WHEN 'secondary' THEN 1
                    ELSE 2
                END,
                observed_at DESC,
                event_key DESC
            LIMIT 1;
            """;
        AddParameter(leadCommand, "$quality_epoch", CurrentQualityEpoch);
        AddParameter(leadCommand, "$since", since.UtcDateTime.ToString("O"));

        string? windowName;
        string? resetsAt;
        string? source;
        string? seriesKey;
        await using (var leadReader =
            await leadCommand.ExecuteReaderAsync(cancellationToken))
        {
            if (!await leadReader.ReadAsync(cancellationToken))
            {
                return Array.Empty<QuotaRunwayObservation>();
            }

            windowName = leadReader.GetString(0);
            resetsAt = leadReader.IsDBNull(1) ? null : leadReader.GetString(1);
            source = leadReader.GetString(2);
            seriesKey = leadReader.IsDBNull(3) ? null : leadReader.GetString(3);
        }

        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            WITH ranked_minutes AS (
                SELECT
                    observed_at,
                    window_name,
                    used_percent,
                    window_minutes,
                    resets_at,
                    plan_type,
                    source,
                    fetched_at,
                    provenance,
                    event_key,
                    ROW_NUMBER() OVER (
                        PARTITION BY strftime(
                            '%Y-%m-%dT%H:%M',
                            observed_at)
                        ORDER BY
                            COALESCE(fetched_at, observed_at) DESC,
                            observed_at DESC,
                            event_key DESC
                    ) AS minute_rank
                FROM ({BuildQuotaSeriesRowsSql()})
                WHERE provider = 'codex'
                  AND quality_epoch = $quality_epoch
                  AND observed_at >= $since
                  AND window_name = $window_name COLLATE NOCASE
                  AND source = $source
                  AND (
                        series_key = $series_key
                        OR (series_key IS NULL AND $series_key IS NULL)
                  )
                  AND (
                        (resets_at IS NULL AND $resets_at IS NULL)
                        OR (
                            resets_at IS NOT NULL
                            AND $resets_at IS NOT NULL
                            AND ABS(
                                (julianday(resets_at)
                                    - julianday($resets_at)) * 1440.0)
                                <= $reset_tolerance_minutes
                        )
                  )
            )
            SELECT
                observed_at,
                window_name,
                used_percent,
                window_minutes,
                resets_at,
                plan_type,
                source,
                fetched_at,
                provenance
            FROM ranked_minutes
            WHERE minute_rank = 1
            ORDER BY observed_at DESC, event_key DESC
            LIMIT $limit;
            """;
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        AddParameter(command, "$since", since.UtcDateTime.ToString("O"));
        AddParameter(command, "$window_name", windowName);
        AddParameter(command, "$source", source);
        AddParameter(command, "$series_key", seriesKey);
        AddParameter(command, "$resets_at", resetsAt);
        AddParameter(
            command,
            "$reset_tolerance_minutes",
            RunwayResetToleranceMinutes);
        AddParameter(command, "$limit", limit);

        var descending = new List<QuotaRunwayObservation>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            descending.Add(
                new QuotaRunwayObservation(
                    DateTimeOffset.Parse(reader.GetString(0)),
                    reader.GetString(1),
                    reader.GetDouble(2),
                    reader.IsDBNull(3) ? null : reader.GetInt32(3),
                    reader.IsDBNull(4)
                        ? null
                        : DateTimeOffset.Parse(reader.GetString(4)),
                    reader.IsDBNull(5) ? null : reader.GetString(5),
                    reader.GetString(6),
                    reader.IsDBNull(7)
                        ? null
                        : DateTimeOffset.Parse(reader.GetString(7)),
                    Enum.TryParse<ProvenanceGrade>(
                        reader.GetString(8),
                        out var provenance)
                        ? provenance
                        : ProvenanceGrade.StaleOrUnknown));
        }

        descending.Reverse();
        return descending;
    }

    public async Task<IReadOnlyList<ContextRunwayObservation>>
        GetContextRunwayObservationsAsync(
            string sessionId,
            DateTimeOffset since,
            int limit = MaximumRunwayObservationCount,
            CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        limit = Math.Clamp(limit, 2, MaximumRunwayObservationCount);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            WITH response_events AS (
                SELECT
                    response.observed_at,
                    response.conversation_id,
                    response.input_tokens,
                    COALESCE(
                        (
                            SELECT context_event.context_window
                            FROM otel_events AS context_event
                            WHERE context_event.conversation_id =
                                    response.conversation_id
                              AND context_event.context_window > 0
                              AND context_event.observed_at <=
                                    response.observed_at
                            ORDER BY
                                context_event.observed_at DESC,
                                context_event.event_key DESC
                            LIMIT 1
                        ),
                        sessions.context_window) AS context_window,
                    response.provenance
                FROM otel_events AS response
                LEFT JOIN sessions
                    ON sessions.provider = 'codex'
                    AND sessions.session_id = response.conversation_id
                    AND sessions.quality_epoch = $quality_epoch
                WHERE response.conversation_id = $session_id
                  AND response.observed_at >= $since
                  AND response.event_name IN (
                        'codex.sse_event',
                        'codex.websocket_event')
                  AND response.event_kind = 'response.completed'
                  AND response.input_tokens IS NOT NULL
                  AND response.input_tokens >= 0
            )
            SELECT
                observed_at,
                conversation_id,
                input_tokens,
                context_window,
                provenance
            FROM response_events
            WHERE context_window IS NOT NULL
              AND context_window > 0
            ORDER BY observed_at DESC
            LIMIT $limit;
            """;
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        AddParameter(command, "$session_id", sessionId.Trim());
        AddParameter(command, "$since", since.UtcDateTime.ToString("O"));
        AddParameter(command, "$limit", limit);

        var descending = new List<ContextRunwayObservation>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                descending.Add(
                    new ContextRunwayObservation(
                        DateTimeOffset.Parse(reader.GetString(0)),
                        reader.GetString(1),
                        reader.GetInt64(2),
                        reader.GetInt64(3),
                        Enum.TryParse<ProvenanceGrade>(
                            reader.GetString(4),
                            out var provenance)
                            ? provenance
                            : ProvenanceGrade.StaleOrUnknown));
            }
        }

        descending.Reverse();
        return descending;
    }
}
