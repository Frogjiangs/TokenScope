using TokenScope.Core.Domain;
using TokenScope.Core.History;

namespace TokenScope.Core.Storage;

public sealed partial class TelemetryRepository
{
    // One read snapshot for all three scopes. The per-file path lookup is
    // ordinal, just like SQLite's default BINARY comparison. Never retain this
    // snapshot across sweeps. Publish still checks the boundary in its transaction.
    internal Task<Dictionary<(string Scope, string Path), SourceContinuityMarker>>
        GetQuotaHistoryMarkersAsync(IReadOnlySet<string> paths, CancellationToken cancellationToken = default) =>
        ReadPositionsAsync(() => QueryQuotaHistoryMarkersAsync(paths, cancellationToken));

    private async Task<Dictionary<(string Scope, string Path), SourceContinuityMarker>>
        QueryQuotaHistoryMarkersAsync(IReadOnlySet<string> paths, CancellationToken cancellationToken)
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
            result.Add((scope, path), WithWaiting(new SourceContinuityMarker(scope, path,
                reader.GetInt64(2), reader.GetString(3), DateTimeOffset.Parse(reader.GetString(4))), scope, path)!);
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
        await WaitForProgressAnnouncementAsync(cancellationToken);
        SourceContinuityMarker? knownIdentity = null;
        if (identity is not null)
        {
            await VerifyActiveSourceAsync(connection, transaction, marker.SourcePath, false, cancellationToken);
            knownIdentity = await VerifyActiveIdentityAsync(connection, transaction, marker, expectedMarker, identity, cancellationToken);
        }
        var actual = await ReadSourceContinuityMarkerAsync(connection, transaction,
            marker.Scope, marker.SourcePath, cancellationToken);
        if (actual != expectedMarker && identity is not null) throw new HistoryCandidateChangedException();
        if (actual != expectedMarker)
            throw new InvalidOperationException("The quota history boundary changed before publication.");
        if (identity is null)
            await StoreWaitingPositionsAsync(connection, transaction, marker.SourcePath, cancellationToken);
        var inserted = 0;
        foreach (var sample in samples.DistinctBy(static sample => sample.EventKey))
        {
            if (await InsertQuotaSampleCoreAsync(connection, transaction, sample, cancellationToken))
                inserted++;
        }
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
        // A half-read oversized line is resumed from its own marker, which must match the stored position.
        var positionWaits = await clear.ExecuteNonQueryAsync(cancellationToken) == 0
            && knownIdentity is not null && !discardingOversizedLine && MayWait(expectedMarker, marker);
        var identityMarker = marker with { Scope = marker.Scope + "-active-identity", Fingerprint = identity ?? string.Empty };
        if (!positionWaits)
        {
            if (identity is not null)
                await UpsertSourceContinuityMarkerCoreAsync(connection, transaction, identityMarker, cancellationToken);
            await UpsertSourceContinuityMarkerCoreAsync(connection, transaction, marker, cancellationToken);
        }
        verify?.Invoke();
        await CommitWithPositionAsync(() => transaction.CommitAsync(cancellationToken),
            identity is null ? null : SourceProgressBuffer.Quota, marker.SourcePath, positionWaits
                ? [(marker.Scope, expectedMarker!, marker), (identityMarker.Scope, knownIdentity!, identityMarker)]
                : []);
        if (actual != marker || inserted > 0) MarkHistoryCommitted(inserted > 0);
        return inserted;
    }
}
