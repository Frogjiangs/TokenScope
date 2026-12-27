using TokenScope.Core.Domain;

namespace TokenScope.Core.Storage;

public sealed partial class TelemetryRepository
{
    /// <summary>
    /// Atomically inserts or replaces a source diagnostic only while the
    /// caller's observed database state is still current.
    /// </summary>
    public async Task<bool> TryReplaceSourceDiagnosticAsync(
        SourceDiagnostic? expected,
        SourceDiagnostic replacement,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(replacement);
        ArgumentException.ThrowIfNullOrWhiteSpace(replacement.SourceId);
        if (expected is not null
            && !string.Equals(
                expected.SourceId,
                replacement.SourceId,
                StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "Expected and replacement diagnostics must have the same source ID.",
                nameof(replacement));
        }

        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        if (expected is null)
        {
            command.CommandText =
                """
                INSERT INTO source_diagnostics (
                    source_id, provider, state, message, updated_at, parsed_events,
                    parse_errors, skipped_oversized_lines, coverage_percent,
                    last_attempt_at, last_success_at, last_failure_code
                ) VALUES (
                    $source_id, $provider, $state, $message, $updated_at, $parsed_events,
                    $parse_errors, $skipped_oversized_lines, $coverage_percent,
                    $last_attempt_at, $last_success_at, $last_failure_code
                )
                ON CONFLICT(source_id) DO NOTHING;
                """;
        }
        else
        {
            command.CommandText =
                """
                UPDATE source_diagnostics
                SET
                    provider = $provider,
                    state = $state,
                    message = $message,
                    updated_at = $updated_at,
                    parsed_events = $parsed_events,
                    parse_errors = $parse_errors,
                    skipped_oversized_lines = $skipped_oversized_lines,
                    coverage_percent = $coverage_percent,
                    last_attempt_at = $last_attempt_at,
                    last_success_at = $last_success_at,
                    last_failure_code = $last_failure_code
                WHERE source_id = $expected_source_id
                  AND state = $expected_state
                  AND message = $expected_message
                  AND updated_at = $expected_updated_at;
                """;
            AddParameter(command, "$expected_source_id", expected.SourceId);
            AddParameter(command, "$expected_state", expected.State);
            AddParameter(command, "$expected_message", expected.Message);
            AddParameter(
                command,
                "$expected_updated_at",
                expected.UpdatedAt.UtcDateTime.ToString("O"));
        }

        AddParameter(command, "$source_id", replacement.SourceId);
        AddParameter(command, "$provider", replacement.Provider);
        AddParameter(command, "$state", replacement.State);
        AddParameter(command, "$message", replacement.Message);
        AddParameter(
            command,
            "$updated_at",
            replacement.UpdatedAt.UtcDateTime.ToString("O"));
        AddParameter(command, "$parsed_events", replacement.ParsedEvents);
        AddParameter(command, "$parse_errors", replacement.ParseErrors);
        AddParameter(
            command,
            "$skipped_oversized_lines",
            replacement.SkippedOversizedLines);
        AddParameter(
            command,
            "$coverage_percent",
            replacement.CoveragePercent);
        TelemetryRepository.AddParameter(
            command,
            "$last_attempt_at",
            replacement.LastAttemptAt?.UtcDateTime.ToString("O"));
        TelemetryRepository.AddParameter(
            command,
            "$last_success_at",
            replacement.LastSuccessAt?.UtcDateTime.ToString("O"));
        TelemetryRepository.AddParameter(
            command,
            "$last_failure_code",
            replacement.LastFailureCode);

        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }
}
