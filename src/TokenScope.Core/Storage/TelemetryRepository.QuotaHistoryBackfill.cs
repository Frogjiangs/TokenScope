using TokenScope.Core.Domain;
using TokenScope.Core.History;

namespace TokenScope.Core.Storage;

public sealed partial class TelemetryRepository
{
    // One read snapshot for all three scopes. The per-file path lookup is
    // ordinal, just like SQLite's default BINARY comparison. Never retain this
    // snapshot across sweeps. Publish still checks the boundary in its transaction.
    internal async Task<Dictionary<(string Scope, string Path), SourceContinuityMarker>>
        GetQuotaHistoryMarkersAsync(IReadOnlySet<string> paths, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = new Dictionary<(string Scope, string Path), SourceContinuityMarker>();
        if (paths.Count == 0) return result;
        using var measured = CollectorMetrics?.Measure("history.quota.markers");
        var exact = paths is HashSet<string> set && set.Comparer == StringComparer.Ordinal
            ? set : paths.ToHashSet(StringComparer.Ordinal);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT scope, source_path, byte_offset, fingerprint, updated_at
            FROM source_continuity_markers
            WHERE scope IN ($quota, $discard, $non_token)
              AND quality_epoch = $epoch;
            """;
        AddParameter(command, "$quota", CodexQuotaHistoryBackfill.ContinuityScope);
        AddParameter(command, "$discard", CodexQuotaHistoryBackfill.DiscardScope);
        AddParameter(command, "$non_token", CodexQuotaHistoryBackfill.NonTokenDiscardScope);
        AddParameter(command, "$epoch", CurrentQualityEpoch);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var path = reader.GetString(1);
            if (!exact.Contains(path)) continue;
            var scope = reader.GetString(0);
            result.Add((scope, path), new SourceContinuityMarker(scope, path,
                reader.GetInt64(2), reader.GetString(3), DateTimeOffset.Parse(reader.GetString(4))));
        }
        return result;
    }

    internal async Task<int> PublishQuotaHistoryChunkAsync(
        IReadOnlyList<QuotaSampleWrite> samples,
        SourceContinuityMarker marker,
        SourceContinuityMarker? expectedMarker,
        bool discardingOversizedLine,
        bool discardingNonTokenOversizedLine,
        CancellationToken cancellationToken,
        ActivePrefixRead? source = null)
    {
        var verify = source is null ? null : await source.VerifyAsync(
            marker.ByteOffset, marker.Fingerprint, discardingOversizedLine, cancellationToken);
        var identity = source?.Identity;
        await using var connection = await OpenAsync(cancellationToken);
        if (identity is not null) ActiveWriteConnectionOpened?.Invoke(connection);
        await using var transaction = connection.BeginTransaction(deferred: false);
        if (identity is not null)
        {
            await VerifyActiveSourceAsync(connection, transaction, marker.SourcePath, false, cancellationToken);
            await VerifyActiveIdentityAsync(connection, transaction, marker, expectedMarker, identity, cancellationToken);
        }
        var actual = await ReadSourceContinuityMarkerAsync(connection, transaction,
            marker.Scope, marker.SourcePath, cancellationToken);
        if (actual != expectedMarker && identity is not null) throw new HistoryCandidateChangedException();
        if (actual != expectedMarker)
            throw new InvalidOperationException("The quota history boundary changed before publication.");
        var inserted = 0;
        foreach (var sample in samples.DistinctBy(static sample => sample.EventKey))
        {
            if (await InsertQuotaSampleCoreAsync(connection, transaction, sample, cancellationToken))
                inserted++;
        }
        await UpsertSourceContinuityMarkerCoreAsync(connection, transaction, marker, cancellationToken);
        var discardScope = discardingOversizedLine
            ? discardingNonTokenOversizedLine ? CodexQuotaHistoryBackfill.NonTokenDiscardScope : CodexQuotaHistoryBackfill.DiscardScope
            : string.Empty;
        if (discardingOversizedLine)
            await UpsertSourceContinuityMarkerCoreAsync(connection, transaction,
                marker with { Scope = discardScope }, cancellationToken);
        await using var clear = connection.CreateCommand();
        clear.Transaction = transaction;
        clear.CommandText = "DELETE FROM source_continuity_markers WHERE scope IN ($normal, $non_token) AND scope <> $keep AND source_path=$path;";
        AddParameter(clear, "$normal", CodexQuotaHistoryBackfill.DiscardScope);
        AddParameter(clear, "$non_token", CodexQuotaHistoryBackfill.NonTokenDiscardScope);
        AddParameter(clear, "$keep", discardScope);
        AddParameter(clear, "$path", marker.SourcePath);
        await clear.ExecuteNonQueryAsync(cancellationToken);
        verify?.Invoke();
        await transaction.CommitAsync(cancellationToken);
        if (actual != marker || inserted > 0) MarkHistoryCommitted(inserted > 0);
        return inserted;
    }
}
