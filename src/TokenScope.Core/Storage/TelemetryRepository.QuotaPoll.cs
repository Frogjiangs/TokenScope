using System.Runtime.ExceptionServices;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Domain;

namespace TokenScope.Core.Storage;

/// <summary>What one answer of the quota service leaves in the ledger.</summary>
/// <param name="Links">The account links, given the slots of the windows this poll stored: they name them as evidence.</param>
/// <param name="Diagnostic">The state of the source. Without a time of success it keeps the last one.</param>
internal sealed record CodexQuotaPollWrite(
    IReadOnlyList<QuotaSampleWrite> Samples,
    QuotaAccountScopeV12? AccountScope,
    IReadOnlyList<CodexRateLimitObservation> Observations,
    Func<int, IReadOnlyList<CodexRateLimitAccountLink>> Links,
    SourceDiagnostic Diagnostic);

/// <param name="Refused">Why the observations or their links were not stored. The rest of the poll was.</param>
internal sealed record CodexQuotaPollResult(int Observations, int Links, Exception? Refused);

public sealed partial class TelemetryRepository
{
    /// <summary>
    /// Stores a quota poll in one transaction, so that a power cut leaves all of it or nothing. The observations and
    /// their account links are extra evidence: when they are refused, the readings and the diagnostic still stand.
    /// </summary>
    internal async Task<CodexQuotaPollResult> StoreCodexQuotaPollAsync(
        CodexQuotaPollWrite poll,
        CancellationToken cancellationToken)
    {
        // The order decides which reading of a series the admission sees first.
        var scoped = poll.AccountScope is null ? null : poll.Samples
            .Select(sample => CreateQuotaEnvelopeV12(sample, poll.AccountScope))
            .OrderBy(static item => item.Sample.Timestamp)
            .ThenBy(static item => item.Sample.EventKey, StringComparer.Ordinal)
            .ToArray();
        foreach (var envelope in scoped ?? [])
        {
            ValidateQuotaEnvelopeV12(envelope);
        }

        Exception? refused = null;
        var observationLayoutVersion = 0;
        if (poll.Observations.Count > 0)
        {
            try
            {
                // Creates the tables once, in a transaction of its own.
                observationLayoutVersion = await EnsureCodexRateLimitObservationSchemaVersionAsync(cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                refused = exception;
            }
        }

        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction(deferred: false);
        var stored = new List<QuotaSampleWrite>();
        if (scoped is not null)
        {
            foreach (var envelope in scoped)
            {
                var outcome = await StoreQuotaSampleV12CoreAsync(connection, transaction, envelope, cancellationToken);
                if (!outcome.Duplicate) stored.Add(envelope.Sample);
            }
        }
        else
        {
            // Without a known account a reading takes the legacy path. It must
            // not disappear because an optional identity is missing.
            foreach (var sample in poll.Samples)
            {
                if (await InsertQuotaSampleCoreAsync(connection, transaction, sample, cancellationToken)) stored.Add(sample);
            }
        }

        var (observations, links) = (0, 0);
        if (poll.Observations.Count > 0 && refused is null)
        {
            var slots = stored.Aggregate(0, static (all, sample) => all | QuotaPollEvidence.Slot(sample.Quota.WindowName));
            // Two steps: the observations stay when only their links are refused.
            refused = await TryStoreQuotaEvidenceAsync(transaction, async () =>
                    observations = await InsertCodexRateLimitObservationsCoreAsync(
                        connection, transaction, poll.Observations, observationLayoutVersion, cancellationToken), cancellationToken)
                ?? await TryStoreQuotaEvidenceAsync(transaction, async () =>
                    links = await InsertCodexRateLimitAccountLinksCoreAsync(
                        connection, transaction, poll.Links(slots), cancellationToken), cancellationToken);
        }

        var diagnostic = poll.Diagnostic;
        if (diagnostic.LastSuccessAt is null)
        {
            await using var previous = connection.CreateCommand();
            previous.Transaction = transaction;
            previous.CommandText = "SELECT last_success_at FROM source_diagnostics WHERE source_id = $source_id;";
            AddParameter(previous, "$source_id", diagnostic.SourceId);
            if (await previous.ExecuteScalarAsync(cancellationToken) is string lastSuccess)
                diagnostic = diagnostic with { LastSuccessAt = DateTimeOffset.Parse(lastSuccess) };
        }
        await UpsertSourceDiagnosticAsync(connection, transaction, diagnostic, cancellationToken);

        await transaction.CommitAsync(cancellationToken);
        if (stored.Count > 0 || observations > 0 || links > 0) MarkCodexCommitted();
        return new CodexQuotaPollResult(observations, links, refused);
    }

    private static async Task<Exception?> TryStoreQuotaEvidenceAsync(
        SqliteTransaction transaction, Func<Task> step, CancellationToken cancellationToken)
    {
        const string savepoint = "evidence";
        await transaction.SaveAsync(savepoint, cancellationToken);
        try
        {
            await step();
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            try
            {
                await transaction.RollbackAsync(savepoint, CancellationToken.None);
                await transaction.ReleaseAsync(savepoint, CancellationToken.None);
            }
            catch
            {
                // FULL and IOERR can abort the whole transaction. The collector needs that original
                // error code to back off, even when SQLite has already discarded the savepoint.
                ExceptionDispatchInfo.Throw(exception);
            }
            return exception;
        }

        await transaction.ReleaseAsync(savepoint, cancellationToken);
        return null;
    }
}
