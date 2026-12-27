namespace TokenScope.Core.Storage;

public sealed partial class TelemetryRepository
{
    /// <summary>
    /// Codex sessions whose model was never recorded. Before older
    /// observations could fill a missing model, a sub-agent whose turn
    /// context predated the row's latest token event kept NULL forever.
    /// </summary>
    internal async Task<IReadOnlyList<string>> GetCodexSessionsMissingModelAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT session_id
            FROM sessions
            WHERE provider = 'codex'
              AND quality_epoch = $quality_epoch
              AND NULLIF(TRIM(model), '') IS NULL
            ORDER BY last_event_at DESC
            LIMIT 5000;
            """;
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        var result = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(reader.GetString(0));
        }

        return result;
    }

    /// <summary>
    /// Fills a missing session model only; a recorded model is never replaced.
    /// </summary>
    internal async Task<bool> FillMissingSessionModelAsync(
        string sessionId,
        string model,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            UPDATE sessions
            SET model = $model
            WHERE provider = 'codex'
              AND session_id = $session_id
              AND quality_epoch = $quality_epoch
              AND NULLIF(TRIM(model), '') IS NULL;
            """;
        AddParameter(command, "$model", model.Trim());
        AddParameter(command, "$session_id", sessionId);
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }
}
