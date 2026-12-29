using TokenScope.Core.Harnesses.Collectors;

namespace TokenScope.Core.Harnesses;

internal sealed record Tier1PlatformCoverage(
    string Platform,
    DateTimeOffset Until,
    IReadOnlyList<(string SessionId, DateTimeOffset Until)> Sessions,
    IReadOnlyList<(string ResponseFingerprint, DateTimeOffset Until)> Responses);

// The native collectors combine Windows and WSL in one result. The probe identifies
// only the first root and EventsRead includes partial usage. Observe the actual
// successful writes for this pass without retaining payloads or querying the ledger.
internal sealed class Tier1CoverageStore(IHarnessUsageStore inner, IHarnessCollector collector, DateTimeOffset nowUtc)
    : IHarnessUsageStore
{
    private sealed class PlatformEvidence(DateTimeOffset latest)
    {
        public DateTimeOffset Latest = latest;
        public Dictionary<string, DateTimeOffset> Sessions { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, DateTimeOffset> Responses { get; } = new(StringComparer.Ordinal);
    }

    private static readonly TimeSpan ActiveWindow = TimeSpan.FromMinutes(10);
    private readonly string _harnessId = HarnessIds.Normalize(collector.HarnessId);
    private readonly long _skippedBefore = SkippedResponses(collector);
    private readonly Dictionary<string, PlatformEvidence?> _evidenceByPlatform = new(StringComparer.Ordinal);

    // These collectors can skip unusable responses without reporting a file-level error.
    private static long SkippedResponses(IHarnessCollector source) => source switch
    {
        GeminiCliCollector gemini => gemini.SkippedMessages,
        OpenCodeStandaloneCollector openCode => openCode.SkippedRows,
        _ => 0
    };

    internal IEnumerable<Tier1PlatformCoverage> Coverage()
    {
        if (SkippedResponses(collector) != _skippedBefore) yield break;
        foreach (var (platform, evidence) in _evidenceByPlatform)
        {
            if (evidence is null) continue;
            yield return new Tier1PlatformCoverage(
                platform,
                evidence.Latest + ActiveWindow,
                evidence.Sessions.Select(static pair => (SessionId: pair.Key, Until: pair.Value + ActiveWindow)).ToArray(),
                evidence.Responses.Select(static pair => (ResponseFingerprint: pair.Key, Until: pair.Value + ActiveWindow)).ToArray());
        }
    }

    public Task<HarnessUsageWriteResult> UpsertUsageEventsAsync(
        IReadOnlyList<HarnessUsageEvent> events, CancellationToken cancellationToken = default) =>
        ObserveAsync(events, inner.UpsertUsageEventsAsync(events, cancellationToken));

    public Task<HarnessUsageWriteResult> UpsertUsageEventsAsync(
        IReadOnlyList<HarnessUsageEvent> events, HarnessDedupContext? dedupContext,
        CancellationToken cancellationToken = default) =>
        ObserveAsync(events, inner.UpsertUsageEventsAsync(events, dedupContext, cancellationToken));

    private async Task<HarnessUsageWriteResult> ObserveAsync(
        IReadOnlyList<HarnessUsageEvent> events, Task<HarnessUsageWriteResult> write)
    {
        var result = await write.ConfigureAwait(false);
        foreach (var usage in events)
        {
            var observedAt = usage.ObservedAt.ToUniversalTime();
            if (usage.HarnessSourceTier != HarnessSourceTier.NativeResponseLedger
                || usage.PlatformEnv is not (HarnessPlatformEnvs.Windows or HarnessPlatformEnvs.Wsl)
                || observedAt > nowUtc || nowUtc - observedAt >= ActiveWindow
                || usage.ExecutionHarnessId != _harnessId)
                continue;

            // A partial record invalidates the platform even when the batch also contains exact rows.
            var platform = usage.PlatformEnv;
            if (usage.Exactness != HarnessExactness.Exact || result.ConflictCount != 0)
            {
                _evidenceByPlatform[platform] = null;
                continue;
            }

            if (usage.TotalTokens <= 0) continue;

            if (!_evidenceByPlatform.TryGetValue(platform, out var evidence))
            {
                evidence = new PlatformEvidence(observedAt);
                _evidenceByPlatform[platform] = evidence;
            }
            else if (evidence is null)
            {
                continue;
            }
            else if (observedAt > evidence.Latest)
            {
                evidence.Latest = observedAt;
            }

            RecordSession(evidence.Sessions, usage.SessionId, observedAt);
            RecordSession(evidence.Sessions, usage.ParentSessionId, observedAt);
            RecordSession(evidence.Sessions, usage.RootSessionId, observedAt);

            if (!string.IsNullOrWhiteSpace(usage.ResponseId))
            {
                var provider = BillingProviderIds.Resolve(
                    usage.BillingProviderId,
                    usage.ModelNormalized ?? usage.ModelRaw);
                var fpResp = HarnessFingerprints.ComputeLevel1ResponseFingerprint(provider, usage.ResponseId);
                RecordLatest(evidence.Responses, fpResp, observedAt);
            }
        }
        return result;
    }

    private static void RecordSession(Dictionary<string, DateTimeOffset> sessions, string? sessionId, DateTimeOffset observedAt)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return;
        RecordLatest(sessions, sessionId.Trim().ToLowerInvariant(), observedAt);
    }

    private static void RecordLatest(Dictionary<string, DateTimeOffset> table, string key, DateTimeOffset observedAt)
    {
        if (!table.TryGetValue(key, out var latest) || observedAt > latest)
            table[key] = observedAt;
    }

    public Task EnsureSchemaAsync(CancellationToken cancellationToken = default) =>
        inner.EnsureSchemaAsync(cancellationToken);
    public Task UpsertRegistryEntryAsync(HarnessRegistryEntry entry, CancellationToken cancellationToken = default) =>
        inner.UpsertRegistryEntryAsync(entry, cancellationToken);
    public Task UpsertRegistryEntriesAsync(IReadOnlyList<HarnessRegistryEntry> entries, CancellationToken cancellationToken = default) =>
        inner.UpsertRegistryEntriesAsync(entries, cancellationToken);
    public Task<IReadOnlyList<HarnessRegistryEntry>> GetRegistryEntriesAsync(bool includeNotInstalled = false, CancellationToken cancellationToken = default) =>
        inner.GetRegistryEntriesAsync(includeNotInstalled, cancellationToken);
    public Task<int> ReconcileHigherTierEventsAsync(IReadOnlyList<HarnessUsageEvent> higherTierEvents, CancellationToken cancellationToken = default) =>
        inner.ReconcileHigherTierEventsAsync(higherTierEvents, cancellationToken);
    public Task<HarnessCheckpoint?> GetCheckpointAsync(string harnessId, string sourcePath, CancellationToken cancellationToken = default) =>
        inner.GetCheckpointAsync(harnessId, sourcePath, cancellationToken);
    public Task UpsertCheckpointAsync(HarnessCheckpoint checkpoint, CancellationToken cancellationToken = default) =>
        inner.UpsertCheckpointAsync(checkpoint, cancellationToken);
    public Task UpsertCheckpointsAsync(IReadOnlyList<HarnessCheckpoint> checkpoints, CancellationToken cancellationToken = default) =>
        inner.UpsertCheckpointsAsync(checkpoints, cancellationToken);
    public Task<HarnessUsageOverviewSnapshot> GetUsageOverviewAsync(DateTimeOffset? fromUtc = null, DateTimeOffset? toUtc = null, CancellationToken cancellationToken = default) =>
        inner.GetUsageOverviewAsync(fromUtc, toUtc, cancellationToken);
    public Task<IReadOnlyList<HarnessUsageBreakdownRow>> GetUsageByHarnessAsync(DateTimeOffset? fromUtc = null, DateTimeOffset? toUtc = null, CancellationToken cancellationToken = default) =>
        inner.GetUsageByHarnessAsync(fromUtc, toUtc, cancellationToken);
    public Task<IReadOnlyList<BillingProviderUsageBreakdownRow>> GetUsageByBillingProviderAsync(DateTimeOffset? fromUtc = null, DateTimeOffset? toUtc = null, CancellationToken cancellationToken = default) =>
        inner.GetUsageByBillingProviderAsync(fromUtc, toUtc, cancellationToken);
}
