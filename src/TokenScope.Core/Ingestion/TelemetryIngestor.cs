using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using TokenScope.Core.Configuration;
using TokenScope.Core.Domain;
using TokenScope.Core.IO;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;

namespace TokenScope.Core.Ingestion;

public sealed record IngestResult(
    bool Relevant,
    bool Persisted,
    string? Kind,
    string? SessionId,
    string? Error)
{
    public string? ErrorCode { get; init; }
    internal bool HasSupplementalRateLimit { get; init; }

    public string? ErrorFieldPath { get; init; }

    public IReadOnlyList<SchemaCompatibilityWarning> CompatibilityWarnings { get; init; } =
        Array.Empty<SchemaCompatibilityWarning>();

    public TokenSample? PendingTokenSample { get; init; }

    public IReadOnlyList<QuotaSampleWrite> PendingQuotaSamples { get; init; } =
        Array.Empty<QuotaSampleWrite>();

    public IReadOnlyList<ToolObservation> PendingToolObservations { get; init; } =
        Array.Empty<ToolObservation>();

    public IReadOnlyList<MessageObservation> PendingMessageObservations { get; init; } =
        Array.Empty<MessageObservation>();
}

public sealed partial class TelemetryIngestor
{
    private const int ForkAnchorTailBytes = 8 * 1024 * 1024;
    private const int ReconstructionChunkBytes = 64 * 1024;
    private const int MaximumReconstructionLineBytes = 16 * 1024 * 1024;
    private const int OversizedHeadProbeBytes = 8 * 1024;
    private const int DefaultMaxResidentStates = 128;
    private static readonly TimeSpan DefaultIdleEvictionThreshold = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan DefaultArchivedIdleThreshold = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DefaultEvictionSweepInterval = TimeSpan.FromSeconds(30);

    private readonly CodexEventParser _parser;
    private readonly TelemetryRepository _repository;
    private readonly FixtureSources? _fixture;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _idleEvictionThreshold;
    private readonly TimeSpan _archivedIdleThreshold;
    private readonly TimeSpan _evictionSweepInterval;
    private readonly int _maxResidentStates;
    private readonly ConcurrentDictionary<string, StateEntry> _states =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly object _pinGate = new();
    private readonly Dictionary<string, int> _pinnedSources =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<PathDigest, ResurrectableSource> _resurrectableSources = [];
    private long _touchSequence;
    private long _lastSweepUtcTicks;
    private int _lastSweepFloor;
    private int _sweepRunning;
    private long _evictedStateCount;
    private long _disposedGateCount;
    private long _resurrectedStateCount;

    public TelemetryIngestor(CodexEventParser parser, TelemetryRepository repository,
        FixtureSources? fixture = null)
        : this(
            parser,
            repository,
            fixture,
            TimeProvider.System,
            DefaultIdleEvictionThreshold,
            DefaultArchivedIdleThreshold,
            DefaultEvictionSweepInterval,
            DefaultMaxResidentStates)
    {
    }

    internal TelemetryIngestor(
        CodexEventParser parser,
        TelemetryRepository repository,
        FixtureSources? fixture,
        TimeProvider? timeProvider,
        TimeSpan? idleEvictionThreshold = null,
        TimeSpan? archivedIdleThreshold = null,
        TimeSpan? evictionSweepInterval = null,
        int? maxResidentStates = null)
    {
        _parser = parser;
        _repository = repository;
        _fixture = fixture;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _idleEvictionThreshold = idleEvictionThreshold ?? DefaultIdleEvictionThreshold;
        _archivedIdleThreshold = archivedIdleThreshold ?? DefaultArchivedIdleThreshold;
        _evictionSweepInterval = evictionSweepInterval ?? DefaultEvictionSweepInterval;
        _maxResidentStates = Math.Max(1, maxResidentStates ?? DefaultMaxResidentStates);
        _lastSweepUtcTicks = _timeProvider.GetUtcNow().UtcTicks;
        _lastSweepFloor = _maxResidentStates;
    }

    internal int ResidentStateCount => _states.Count;

    internal long EvictedStateCount => Volatile.Read(ref _evictedStateCount);

    internal long DisposedGateCount => Volatile.Read(ref _disposedGateCount);

    internal long ResurrectedStateCount => Volatile.Read(ref _resurrectedStateCount);

    internal Func<string, CancellationToken, Task>? BeforeReconstructAsync { get; set; }

    internal Func<string, long, CancellationToken, Task>? AfterReconstructChunkReadAsync { get; set; }

    public async Task<IngestResult> IngestCodexLineAsync(
        string sourcePath,
        string line,
        bool includeContent,
        bool treatTokenAsBaseline,
        string coverage,
        CancellationToken cancellationToken = default,
        bool fullSequentialReplayFromStart = false,
        bool persistTokenObservations = true,
        bool persistActivityObservations = true,
        bool persistSessionObservation = true,
        long? tokenOrdinal = null,
        bool deferTokenPersistence = false)
    {
        ParsedTelemetryEvent? parsed;
        try
        {
            parsed = _parser.Parse(sourcePath, line, includeContent);
        }
        catch (CodexSchemaDriftException exception)
        {
            CodexSchemaCompatibility.Record(exception, sourcePath);
            return new IngestResult(true, false, "token_count", null, exception.Message)
            {
                // This is a scan hint only. The independent reader validates the payload.
                HasSupplementalRateLimit = line.Contains("\"rate_limits\"", StringComparison.Ordinal),
                ErrorCode = exception.Code,
                ErrorFieldPath = exception.FieldPath
            };
        }
        catch (Exception exception) when (exception is System.Text.Json.JsonException or FormatException)
        {
            return new IngestResult(true, false, null, null, exception.Message);
        }

        if (parsed is null)
        {
            return new IngestResult(false, false, null, null, null);
        }

        var entry = AcquireOrCreateEntry(sourcePath);
        var state = entry.State;
        var entered = false;
        try
        {
            await state.Gate.WaitAsync(cancellationToken);
            entered = true;

            if (!entry.ReconstructionChecked)
            {
                var pendingResurrection = IsPendingResurrection(sourcePath);
                if (pendingResurrection && !fullSequentialReplayFromStart)
                {
                    await TryReconstructEvictedStateAsync(
                        state,
                        sourcePath,
                        line,
                        tokenOrdinal,
                        cancellationToken);
                }

                entry.ReconstructionChecked = true;
                if (pendingResurrection)
                {
                    ClearPendingResurrection(sourcePath);
                }
            }

            var compatibilityWarnings = parsed.CompatibilityWarnings.ToList();
            state.Coverage = MergeCoverage(state.Coverage, coverage);
            var advancesEventSequence = parsed.Timestamp >= state.LastEventAt;
            state.LastEventAt = parsed.Timestamp > state.LastEventAt ? parsed.Timestamp : state.LastEventAt;
            ApplyMetadata(state, parsed, advancesEventSequence, compatibilityWarnings);
            await ConfigureForkAncestryAsync(
                state,
                parsed,
                compatibilityWarnings,
                cancellationToken,
                fullSequentialReplayFromStart);
            if (!state.SessionIdentityLocked
                && parsed.Kind == "token_count")
            {
                // Match historical replay: canonical session metadata gets the first
                // opportunity to identify a nonstandard source. Only the first token
                // attribution fixes the deterministic fallback. Metadata-only records
                // must not manufacture a fallback session before canonical metadata.
                state.SessionIdentityLocked = true;
            }

            foreach (var warning in compatibilityWarnings)
            {
                CodexSchemaCompatibility.Record(
                    new CodexSchemaDriftException(warning.EventType, warning.FieldPath, warning.Reason),
                    sourcePath,
                    warning.DegradesCompatibility);
            }

            var persisted = false;
            TokenSample? pendingTokenSample = null;
            var pendingQuotaSamples = new List<QuotaSampleWrite>(2);
            var pendingToolObservations = new List<ToolObservation>(1);
            var pendingMessageObservations = new List<MessageObservation>(1);
            var semanticTokenConflict = false;
            if (parsed.Kind == "token_count" && parsed.TotalTokenUsage is not null)
            {
                var forkForcesBaseline = state.AwaitingCanonicalSessionMeta
                                         || PrepareForkToken(
                                             state,
                                             parsed.TotalTokenUsage,
                                             parsed.LastTokenUsage);
                var usesFallbackIdentity = state.SessionId.StartsWith(
                    "file-",
                    StringComparison.OrdinalIgnoreCase);
                var advancesSequence = parsed.Timestamp > state.LastTokenEventAt
                                       || (parsed.Timestamp == state.LastTokenEventAt
                                           && (state.PreviousTotalForDelta is null
                                               || parsed.TotalTokenUsage.ReportedTotalTokens
                                               >= state.PreviousTotalForDelta.ReportedTotalTokens));
                var monotonic = state.PreviousTotalForDelta is not null
                                && parsed.TotalTokenUsage.IsMonotonicFrom(state.PreviousTotalForDelta);
                var recoveredResetDelta =
                    !treatTokenAsBaseline
                    && !forkForcesBaseline
                    && !usesFallbackIdentity
                    && state.PreviousTotalForDelta is not null
                    && advancesSequence
                    && !monotonic
                        ? GetRecoverableLastUsage(
                            parsed.LastTokenUsage,
                            parsed.TotalTokenUsage)
                        : null;
                var isBaseline = treatTokenAsBaseline
                                 || forkForcesBaseline
                                 || usesFallbackIdentity
                                 || state.PreviousTotalForDelta is null
                                 || !advancesSequence
                                 || (!monotonic && recoveredResetDelta is null);
                TokenUsage? delta = isBaseline
                    ? null
                    : monotonic
                        ? parsed.TotalTokenUsage.DeltaFrom(state.PreviousTotalForDelta!)
                        : recoveredResetDelta;
                var hasZeroDelta = delta is not null && IsZero(delta);

                var sample = new TokenSample(
                    parsed.EventKey,
                    "codex",
                    state.SessionId,
                    parsed.Timestamp,
                    parsed.TotalTokenUsage,
                    delta,
                    isBaseline,
                    usesFallbackIdentity
                        ? ProvenanceGrade.StaleOrUnknown
                        : ProvenanceGrade.LocalExact)
                {
                    LogicalEventKey =
                        tokenOrdinal.HasValue
                        && !state.SessionId.StartsWith(
                            "file-",
                            StringComparison.OrdinalIgnoreCase)
                            ? EventKeyFactory.CreateLogicalToken(
                                "codex",
                                state.SessionId,
                                CanonicalSessionIdentity.LedgerOrdinal(sourcePath, tokenOrdinal.Value))
                            : null,
                    TokenOrdinal = tokenOrdinal.HasValue ? CanonicalSessionIdentity.LedgerOrdinal(sourcePath, tokenOrdinal.Value) : null,
                    SemanticFingerprint = tokenOrdinal.HasValue
                        ? EventKeyFactory.CreateTokenSemanticFingerprint(
                            parsed.Timestamp,
                            parsed.TotalTokenUsage,
                            parsed.LastTokenUsage,
                            parsed.ContextWindow)
                        : null
                };
                if (persistTokenObservations
                    && !forkForcesBaseline
                    && !hasZeroDelta)
                {
                    if (deferTokenPersistence)
                    {
                        var inspectedOutcome = sample.IsBaseline
                            ? TokenSampleWriteOutcome.Applied
                            : await _repository.InspectTokenSampleAsync(
                                sample,
                                cancellationToken);
                        semanticTokenConflict =
                            inspectedOutcome
                            == TokenSampleWriteOutcome.SemanticConflict;
                        if (semanticTokenConflict)
                        {
                            await _repository.EnsureSemanticConflictRecordedAsync(
                                sample,
                                cancellationToken);
                        }
                        else
                        {
                            pendingTokenSample = sample;
                        }
                    }
                    else
                    {
                        var writeOutcome =
                            await _repository.InsertTokenSampleWithOutcomeAsync(
                                sample,
                                cancellationToken);
                        persisted =
                            writeOutcome == TokenSampleWriteOutcome.Applied;
                        semanticTokenConflict =
                            writeOutcome
                            == TokenSampleWriteOutcome.SemanticConflict;
                    }
                }

                // A benign duplicate still represents the accepted logical token,
                // but a quarantined same-ordinal semantic conflict must not replace
                // its cumulative anchor or mutable session projection. Keep such a
                // source resident so replay cannot trust the quarantined line.
                if (semanticTokenConflict)
                {
                    state.HasQuarantinedConflict = true;
                }

                if (!semanticTokenConflict)
                {
                    state.TotalUsage = SelectHigherTotal(
                        state.TotalUsage,
                        parsed.TotalTokenUsage);
                    if (advancesSequence)
                    {
                        state.LastUsage = parsed.LastTokenUsage ?? state.LastUsage;
                        state.PreviousTotalForDelta = parsed.TotalTokenUsage;
                        state.LastTokenEventAt = parsed.Timestamp;
                        state.ContextWindow = parsed.ContextWindow ?? state.ContextWindow;
                        state.PrimaryQuota = parsed.PrimaryQuota ?? state.PrimaryQuota;
                        state.SecondaryQuota = parsed.SecondaryQuota ?? state.SecondaryQuota;
                    }
                }

                if (persistTokenObservations
                    && !forkForcesBaseline
                    && !semanticTokenConflict)
                {
                    foreach (var quota in new[] { parsed.PrimaryQuota, parsed.SecondaryQuota }
                                 .Where(static item => item is not null)
                                 .Cast<QuotaWindow>())
                    {
                        var quotaEventKey = quota.WindowName == "primary"
                            ? parsed.EventKey
                            : EventKeyFactory.Create(
                                parsed.EventKey,
                                "quota:" + quota.WindowName);
                        if (deferTokenPersistence)
                        {
                            pendingQuotaSamples.Add(
                                new QuotaSampleWrite(
                                    quotaEventKey,
                                    "codex",
                                    state.SessionId,
                                    parsed.Timestamp,
                                    quota));
                        }
                        else
                        {
                            await _repository.InsertQuotaSampleAsync(
                                quotaEventKey,
                                "codex",
                                state.SessionId,
                                parsed.Timestamp,
                                quota,
                                cancellationToken);
                        }
                    }
                }
            }
            else if (parsed.Kind == "token_count")
            {
                // A quota-only token_count has no cumulative token observation.
                // Preserve its independent rate-limit windows without changing
                // the token anchor or manufacturing a token sample.
                if (advancesEventSequence)
                {
                    state.PrimaryQuota = parsed.PrimaryQuota ?? state.PrimaryQuota;
                    state.SecondaryQuota = parsed.SecondaryQuota ?? state.SecondaryQuota;
                }

                if (persistTokenObservations)
                {
                    foreach (var quota in new[] { parsed.PrimaryQuota, parsed.SecondaryQuota }
                                 .Where(static item => item is not null)
                                 .Cast<QuotaWindow>())
                    {
                        var quotaEventKey = quota.WindowName == "primary"
                            ? parsed.EventKey
                            : EventKeyFactory.Create(
                                parsed.EventKey,
                                "quota:" + quota.WindowName);
                        if (deferTokenPersistence)
                        {
                            pendingQuotaSamples.Add(
                                new QuotaSampleWrite(
                                    quotaEventKey,
                                    "codex",
                                    state.SessionId,
                                    parsed.Timestamp,
                                    quota));
                        }
                        else
                        {
                            await _repository.InsertQuotaSampleAsync(
                                quotaEventKey,
                                "codex",
                                state.SessionId,
                                parsed.Timestamp,
                                quota,
                                cancellationToken);
                        }
                    }
                }
            }
            else if (persistActivityObservations
                     && !ShouldSuppressForkObservation(state)
                     && parsed.Kind == "tool_call"
                     && !string.IsNullOrWhiteSpace(parsed.ToolName))
            {
                var observation = new ToolObservation(
                    parsed.EventKey,
                    "codex",
                    state.SessionId,
                    parsed.Timestamp,
                    parsed.ToolName,
                    parsed.ToolNamespace,
                    parsed.ToolCallId,
                    parsed.DurationMilliseconds,
                    parsed.ProjectPath ?? state.ProjectPath);
                if (deferTokenPersistence)
                {
                    pendingToolObservations.Add(observation);
                }
                else
                {
                    persisted = await _repository.InsertToolObservationAsync(
                        observation,
                        cancellationToken);
                }
            }
            else if (persistActivityObservations
                     && !ShouldSuppressForkObservation(state)
                     && parsed.Kind == "sub_agent_activity")
            {
                var name = string.IsNullOrWhiteSpace(parsed.SubAgentKind)
                    ? "sub_agent"
                    : "sub_agent:" + parsed.SubAgentKind;
                var observation = new ToolObservation(
                    parsed.EventKey,
                    "codex",
                    state.SessionId,
                    parsed.Timestamp,
                    name,
                    "collaboration",
                    parsed.SubAgentThreadId,
                    null,
                    state.ProjectPath);
                if (deferTokenPersistence)
                {
                    pendingToolObservations.Add(observation);
                }
                else
                {
                    persisted = await _repository.InsertToolObservationAsync(
                        observation,
                        cancellationToken);
                }
            }
            else if (persistActivityObservations
                     && !ShouldSuppressForkObservation(state)
                     && parsed.Kind == "message"
                     && includeContent
                     && !string.IsNullOrWhiteSpace(parsed.Content)
                     && !string.IsNullOrWhiteSpace(parsed.Role))
            {
                var observation = new MessageObservation(
                    parsed.EventKey,
                    "codex",
                    state.SessionId,
                    parsed.Timestamp,
                    parsed.Role,
                    parsed.Content,
                    state.ProjectPath);
                if (deferTokenPersistence)
                {
                    pendingMessageObservations.Add(observation);
                }
                else
                {
                    persisted = await _repository.InsertMessageAsync(
                        observation,
                        cancellationToken);
                }
            }

            var suppressCopiedPrefixSessionWrite =
                fullSequentialReplayFromStart
                && state.SawNonCanonicalSessionMetaBeforeCanonical
                && state.AwaitingCanonicalSessionMeta;
            if (persistSessionObservation
                && state.SessionIdentityLocked
                && !suppressCopiedPrefixSessionWrite)
            {
                // During a proven schema-v4 replay, copied fork history only
                // advances the in-memory inherited-token anchor. Persisting the
                // same provisional child session after every copied token/tool
                // line turns large fork prefixes into thousands of redundant
                // SQLite transactions. Canonical metadata clears Awaiting...,
                // guaranteeing that the resolved child is immediately upserted.
                await _repository.UpsertSessionAsync(state.ToSnapshot(), cancellationToken);
            }

            return new IngestResult(true, persisted, parsed.Kind, state.SessionId, null)
            {
                HasSupplementalRateLimit = parsed.HasSupplementalRateLimit,
                CompatibilityWarnings = compatibilityWarnings,
                PendingTokenSample = pendingTokenSample,
                PendingQuotaSamples = pendingQuotaSamples,
                PendingToolObservations = pendingToolObservations,
                PendingMessageObservations = pendingMessageObservations
            };
        }
        finally
        {
            if (entered)
            {
                TouchEntry(entry);
                state.Gate.Release();
            }

            entry.ReleaseRef();
            TrySweepColdStates(sourcePath);
        }
    }

    // Scheduling only. A cold, changing or ambiguous session keeps FIFO
    // ordering. Do not resolve the project or block on a background reader.
    internal string? EstablishedRootId(string sourcePath)
    {
        var entry = TryAcquireExistingEntry(sourcePath);
        if (entry is null)
            return null;
        var entered = false;
        try
        {
            entered = entry.State.Gate.Wait(0);
            if (!entered)
                return null;
            var state = entry.State;
            return state is { SessionIdentityLocked: true, HasSeenCanonicalSessionMeta: true,
                AwaitingCanonicalSessionMeta: false, ForkAncestryConfigured: true,
                ForkDeclared: false, ParentSessionId: null, SessionKind: "root",
                HasReportedSessionIdentityConflict: false, HasReportedFileNameIdentityMismatch: false }
                ? state.FileNameSessionId : null;
        }
        finally
        {
            if (entered)
                entry.State.Gate.Release();
            entry.ReleaseRef();
        }
    }

    public SessionSnapshot? GetSessionSnapshot(string sourcePath)
    {
        var entry = TryAcquireExistingEntry(sourcePath);
        if (entry is null)
        {
            return null;
        }

        var entered = false;
        try
        {
            entry.State.Gate.Wait();
            entered = true;
            return entry.State.ToSnapshot();
        }
        finally
        {
            if (entered)
            {
                entry.State.Gate.Release();
            }

            entry.ReleaseRef();
        }
    }

    public async Task<bool> PersistSessionSnapshotAsync(
        string sourcePath,
        CancellationToken cancellationToken = default)
    {
        var entry = TryAcquireExistingEntry(sourcePath);
        if (entry is null)
        {
            return false;
        }

        var entered = false;
        try
        {
            await entry.State.Gate.WaitAsync(cancellationToken);
            entered = true;
            await _repository.UpsertSessionAsync(
                entry.State.ToSnapshot(),
                cancellationToken);
            return true;
        }
        finally
        {
            if (entered)
            {
                TouchEntry(entry);
                entry.State.Gate.Release();
            }

            entry.ReleaseRef();
        }
    }

    public bool HasTokenAnchor(string sourcePath)
    {
        var entry = TryAcquireExistingEntry(sourcePath);
        if (entry is null)
        {
            return false;
        }

        var entered = false;
        try
        {
            entry.State.Gate.Wait();
            entered = true;
            return entry.State.PreviousTotalForDelta is not null;
        }
        finally
        {
            if (entered)
            {
                entry.State.Gate.Release();
            }

            entry.ReleaseRef();
        }
    }

    internal IDisposable PinSource(string sourcePath)
    {
        lock (_pinGate)
        {
            _pinnedSources[sourcePath] = _pinnedSources.TryGetValue(sourcePath, out var count)
                ? count + 1
                : 1;
        }

        return new SourcePin(this, sourcePath);
    }

    internal bool IsPendingResurrection(string sourcePath)
    {
        var digest = ComputePathDigest(sourcePath);
        lock (_pinGate)
        {
            return _resurrectableSources.ContainsKey(digest);
        }
    }

    internal bool PendingResurrectionWasForkPrefixComplete(string sourcePath)
    {
        var digest = ComputePathDigest(sourcePath);
        lock (_pinGate)
        {
            return _resurrectableSources.TryGetValue(digest, out var source)
                && source.WasForkPrefixComplete;
        }
    }

    public void ResetSourceState(string sourcePath)
    {
        if (_states.TryRemove(sourcePath, out var removed))
        {
            removed.RetireFromMap();
        }

        var digest = ComputePathDigest(sourcePath);
        lock (_pinGate)
        {
            _resurrectableSources.Remove(digest);
        }
    }

    internal void DiscardUncommittedSourceState(string sourcePath)
    {
        if (_states.TryRemove(sourcePath, out var removed))
        {
            var wasComplete = removed.State.CommittedForkPrefixComplete;
            removed.RetireFromMap();
            var digest = ComputePathDigest(sourcePath);
            lock (_pinGate)
            {
                var previousComplete = _resurrectableSources.TryGetValue(
                        digest,
                        out var previous)
                    && previous.WasForkPrefixComplete;
                _resurrectableSources[digest] = new ResurrectableSource(
                    wasComplete || previousComplete);
            }

            return;
        }

        var missingDigest = ComputePathDigest(sourcePath);
        lock (_pinGate)
        {
            if (!_resurrectableSources.ContainsKey(missingDigest))
            {
                _resurrectableSources[missingDigest] = new ResurrectableSource(false);
            }
        }
    }

    internal async Task<bool> TryReconstructFromConfirmedPrefixAsync(
        string sourcePath,
        long confirmedOffset,
        bool markTrustedAppendBoundary = false,
        CancellationToken cancellationToken = default)
    {
        if (confirmedOffset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(confirmedOffset));
        }

        var entry = AcquireOrCreateEntry(sourcePath);
        var state = entry.State;
        var entered = false;
        try
        {
            await state.Gate.WaitAsync(cancellationToken);
            entered = true;

            if (BeforeReconstructAsync is { } beforeReconstruct)
            {
                await beforeReconstruct(sourcePath, cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();

            if (confirmedOffset == 0)
            {
                entry.ReconstructionChecked = true;
                ClearPendingResurrection(sourcePath);
                return true;
            }

            var readablePath = _fixture is null || _fixture.AllowsSourcePath(sourcePath)
                ? sourcePath
                : null;
            if (readablePath is null || !File.Exists(readablePath))
            {
                throw new IOException(
                    $"Confirmed source '{Path.GetFileName(sourcePath)}' is unavailable for prefix reconstruction.");
            }

            var staged = CreateInitialState(sourcePath);
            try
            {
                var replay = await ReplayConfirmedPrefixFromDiskAsync(
                    staged,
                    sourcePath,
                    readablePath,
                    confirmedOffset,
                    strictBoundary: true,
                    incomingLine: null,
                    incomingTokenOrdinal: null,
                    allowImplicitForkCompletion: markTrustedAppendBoundary,
                    cancellationToken);

                if (markTrustedAppendBoundary && staged.ForkDeclared)
                {
                    // Match MarkTrustedAppendBoundary: allow child-local appends
                    // beyond a verified completed checkpoint while preserving any
                    // historical fork_partial coverage gap.
                    staged.ForkPrefixComplete = true;
                    staged.CommittedForkPrefixComplete = true;
                }
                else if (staged.ForkDeclared && staged.ForkPrefixComplete)
                {
                    // Replay only reads the confirmed prefix up to confirmedOffset,
                    // so fork completion reached within that prefix is already committed.
                    staged.CommittedForkPrefixComplete = true;
                }

                cancellationToken.ThrowIfCancellationRequested();

                if (replay.ReconstructedAny)
                {
                    CopyReconstructedState(staged, state);
                    Interlocked.Increment(ref _resurrectedStateCount);
                }

                entry.ReconstructionChecked = true;
                ClearPendingResurrection(sourcePath);
                return replay.ReconstructedAny;
            }
            finally
            {
                staged.Gate.Dispose();
            }
        }
        finally
        {
            if (entered)
            {
                TouchEntry(entry);
                state.Gate.Release();
            }

            entry.ReleaseRef();
        }
    }

    public void ResetTokenAnchor(string sourcePath)
    {
        var entry = TryAcquireExistingEntry(sourcePath);
        if (entry is null)
        {
            return;
        }

        var entered = false;
        try
        {
            entry.State.Gate.Wait();
            entered = true;
            ClearTokenAnchor(entry.State);
        }
        finally
        {
            if (entered)
            {
                TouchEntry(entry);
                entry.State.Gate.Release();
            }

            entry.ReleaseRef();
        }
    }

    public void MarkTrustedAppendBoundary(string sourcePath)
    {
        var entry = TryAcquireExistingEntry(sourcePath);
        if (entry is null)
        {
            return;
        }

        var entered = false;
        try
        {
            entry.State.Gate.Wait();
            entered = true;
            var state = entry.State;
            if (state.ForkDeclared)
            {
                // The old durable checkpoint and its continuity fingerprint prove
                // that every subsequent byte is child-local. Historical fork usage
                // remains partial, but new appends can safely resume from the seeded
                // cumulative token anchor (or establish a new baseline if none exists).
                state.ForkPrefixComplete = true;
                state.CommittedForkPrefixComplete = true;
            }
        }
        finally
        {
            if (entered)
            {
                TouchEntry(entry);
                entry.State.Gate.Release();
            }

            entry.ReleaseRef();
        }
    }

    internal void MarkSourceCommitted(string sourcePath)
    {
        var entry = TryAcquireExistingEntry(sourcePath);
        if (entry is null)
        {
            return;
        }

        var entered = false;
        try
        {
            entry.State.Gate.Wait();
            entered = true;
            entry.State.CommittedForkPrefixComplete = entry.State.ForkPrefixComplete;
        }
        finally
        {
            if (entered)
            {
                TouchEntry(entry);
                entry.State.Gate.Release();
            }

            entry.ReleaseRef();
        }
    }

    internal bool HasProvenCanonicalSessionIdentity(string sourcePath)
    {
        var entry = TryAcquireExistingEntry(sourcePath);
        if (entry is null)
        {
            return false;
        }

        var entered = false;
        try
        {
            entry.State.Gate.Wait();
            entered = true;
            var state = entry.State;
            return state.SessionIdentityLocked
                && state.HasSeenCanonicalSessionMeta
                && !state.AwaitingCanonicalSessionMeta
                && !CanonicalSessionIdentity.IsFallback(state.SessionId)
                && (state.FileNameSessionId is null
                    || string.Equals(
                        state.SessionId,
                        state.FileNameSessionId,
                        StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (entered)
            {
                entry.State.Gate.Release();
            }

            entry.ReleaseRef();
        }
    }

    internal bool TrySeedTrustedRootTokenAnchor(
        string sourcePath,
        string sessionId,
        TokenUsage previousTotal,
        TokenUsage? lastUsage,
        long? contextWindow)
    {
        var entry = TryAcquireExistingEntry(sourcePath);
        if (entry is null)
        {
            return false;
        }

        var entered = false;
        try
        {
            entry.State.Gate.Wait();
            entered = true;
            var state = entry.State;
            if (!state.SessionIdentityLocked
                || !state.HasSeenCanonicalSessionMeta
                || state.AwaitingCanonicalSessionMeta
                || state.ForkDeclared
                || state.ParentSessionId is not null
                || !string.Equals(state.SessionKind, "root", StringComparison.Ordinal)
                || !string.Equals(state.SessionId, sessionId, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            state.TotalUsage = previousTotal;
            state.LastUsage = lastUsage;
            state.PreviousTotalForDelta = previousTotal;
            state.LastTokenEventAt = DateTimeOffset.MinValue;
            state.ContextWindow = contextWindow;
            state.Coverage = MergeCoverage(state.Coverage, "full_history");
            return true;
        }
        finally
        {
            if (entered)
            {
                TouchEntry(entry);
                entry.State.Gate.Release();
            }

            entry.ReleaseRef();
        }
    }

    public async Task<bool> CompleteForkBootstrapAsync(
        string sourcePath,
        CancellationToken cancellationToken = default,
        bool persistSessionObservation = true)
    {
        var entry = TryAcquireExistingEntry(sourcePath);
        if (entry is null)
        {
            return false;
        }

        var entered = false;
        try
        {
            await entry.State.Gate.WaitAsync(cancellationToken);
            entered = true;
            var state = entry.State;
            if (!state.ForkDeclared
                || state.ForkPrefixComplete
                || state.PreviousTotalForDelta is null
                || state.HasForkBootstrapGap)
            {
                return false;
            }

            // A quiet EOF is not proof that a fork copy has finished: Codex may
            // materialize the copied prefix in several writes. Keep suppressing
            // observations until a trusted parent anchor is actually matched.
            state.HasForkBootstrapGap = true;
            if (persistSessionObservation)
            {
                await _repository.UpsertSessionAsync(state.ToSnapshot(), cancellationToken);
            }

            return true;
        }
        finally
        {
            if (entered)
            {
                TouchEntry(entry);
                entry.State.Gate.Release();
            }

            entry.ReleaseRef();
        }
    }

    internal int EvictColdStates(string? excludeSourcePath = null)
    {
        if (Interlocked.CompareExchange(ref _sweepRunning, 1, 0) != 0)
        {
            return 0;
        }

        try
        {
            return EvictColdStatesCore(excludeSourcePath, _timeProvider.GetUtcNow().UtcTicks);
        }
        finally
        {
            Volatile.Write(ref _sweepRunning, 0);
        }
    }

    private CodexSessionState CreateInitialState(string sourcePath)
    {
        var identity = ResolveCanonicalSessionIdentity(sourcePath, null);
        return new CodexSessionState
        {
            SourcePath = sourcePath,
            SessionId = identity.CanonicalSessionId,
            FileNameSessionId = identity.FileNameSessionId,
            SessionIdentityLocked = identity.FileNameSessionId is not null,
            LastEventAt = DateTimeOffset.MinValue
        };
    }

    private static void ClearTokenAnchor(CodexSessionState state)
    {
        state.TotalUsage = TokenUsage.Empty;
        state.LastUsage = null;
        state.PreviousTotalForDelta = null;
        state.LastTokenEventAt = DateTimeOffset.MinValue;
        state.ContextWindow = null;
        state.PrimaryQuota = null;
        state.SecondaryQuota = null;
    }

    private void TouchEntry(StateEntry entry)
    {
        entry.Touch(
            _timeProvider.GetUtcNow().UtcTicks,
            Interlocked.Increment(ref _touchSequence));
    }

    private void ClearPendingResurrection(string sourcePath)
    {
        var digest = ComputePathDigest(sourcePath);
        lock (_pinGate)
        {
            _resurrectableSources.Remove(digest);
        }
    }

    private bool IsSourcePinned(string sourcePath)
    {
        lock (_pinGate)
        {
            return _pinnedSources.ContainsKey(sourcePath);
        }
    }

    private void UnpinSource(string sourcePath)
    {
        var entry = TryAcquireExistingEntry(sourcePath);
        var entered = false;
        try
        {
            if (entry is not null)
            {
                entry.State.Gate.Wait();
                entered = true;
                TouchEntry(entry);
            }

            lock (_pinGate)
            {
                if (_pinnedSources.TryGetValue(sourcePath, out var count))
                {
                    if (count <= 1)
                    {
                        _pinnedSources.Remove(sourcePath);
                    }
                    else
                    {
                        _pinnedSources[sourcePath] = count - 1;
                    }
                }
            }
        }
        finally
        {
            if (entered)
            {
                entry!.State.Gate.Release();
            }

            entry?.ReleaseRef();
        }

        if (_states.Count > _maxResidentStates)
        {
            Volatile.Write(ref _lastSweepFloor, _maxResidentStates);
        }

        TrySweepColdStates(sourcePath);
    }

    private StateEntry AcquireOrCreateEntry(string sourcePath)
    {
        while (true)
        {
            if (_states.TryGetValue(sourcePath, out var existing))
            {
                if (existing.TryAddRef())
                {
                    return existing;
                }

                _states.TryRemove(new KeyValuePair<string, StateEntry>(sourcePath, existing));
                continue;
            }

            var nowTicks = _timeProvider.GetUtcNow().UtcTicks;
            var sequence = Interlocked.Increment(ref _touchSequence);
            var created = new StateEntry(
                this,
                CreateInitialState(sourcePath),
                nowTicks,
                sequence,
                IsArchivedSourcePath(sourcePath));
            created.TryAddRef(); // refCount = 2 (1 for map ownership, 1 for caller lease)
            if (_states.TryAdd(sourcePath, created))
            {
                return created;
            }

            created.RetireFromMap();
            created.ReleaseRef();
        }
    }

    private StateEntry? TryAcquireExistingEntry(string sourcePath)
    {
        if (!_states.TryGetValue(sourcePath, out var existing) || !existing.TryAddRef())
        {
            return null;
        }

        return existing;
    }

    private void TrySweepColdStates(string excludeSourcePath)
    {
        var nowTicks = _timeProvider.GetUtcNow().UtcTicks;
        var count = _states.Count;
        var overCapacity = count > Volatile.Read(ref _lastSweepFloor);
        var sweepDue = count > 0
            && nowTicks - Volatile.Read(ref _lastSweepUtcTicks) >= _evictionSweepInterval.Ticks;
        if (!overCapacity && !sweepDue)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _sweepRunning, 1, 0) != 0)
        {
            return;
        }

        try
        {
            EvictColdStatesCore(excludeSourcePath, nowTicks);
        }
        finally
        {
            Volatile.Write(ref _sweepRunning, 0);
        }
    }

    private int EvictColdStatesCore(string? excludeSourcePath, long nowTicks)
    {
        Volatile.Write(ref _lastSweepUtcTicks, nowTicks);

        var evicted = 0;
        var collectCapacityCandidates = _states.Count > _maxResidentStates;
        List<(string Key, StateEntry Entry, int Priority, long Sequence)>? candidates = null;

        foreach (var (key, entry) in _states)
        {
            if (excludeSourcePath is not null
                && StringComparer.OrdinalIgnoreCase.Equals(key, excludeSourcePath))
            {
                continue;
            }

            if (!entry.IsUnreferenced || IsSourcePinned(key))
            {
                continue;
            }

            if (TryInspectOrEvictIdle(
                    key,
                    entry,
                    nowTicks,
                    collectCapacityCandidates || _states.Count > _maxResidentStates,
                    out var evictedIdle,
                    out var candidate))
            {
                if (evictedIdle)
                {
                    evicted++;
                }
                else if (candidate.HasValue)
                {
                    candidates ??= new List<(string, StateEntry, int, long)>();
                    candidates.Add(candidate.Value);
                }
            }
        }

        if (candidates is not null && _states.Count > _maxResidentStates)
        {
            candidates.Sort(static (left, right) =>
            {
                var priorityCompare = left.Priority.CompareTo(right.Priority);
                return priorityCompare != 0
                    ? priorityCompare
                    : left.Sequence.CompareTo(right.Sequence);
            });

            foreach (var (key, entry, _, expectedSequence) in candidates)
            {
                if (_states.Count <= _maxResidentStates)
                {
                    break;
                }

                if (TryEvictCapacityCandidate(key, entry, expectedSequence))
                {
                    evicted++;
                }
            }
        }

        Volatile.Write(ref _lastSweepFloor, Math.Max(_maxResidentStates, _states.Count));
        return evicted;
    }

    private static bool IsEvictable(CodexSessionState state)
    {
        return state.SessionIdentityLocked
            && !state.AwaitingCanonicalSessionMeta
            && !state.HasQuarantinedConflict
            && (!state.ForkDeclared || state.ForkPrefixComplete);
    }

    private bool TryInspectOrEvictIdle(
        string key,
        StateEntry entry,
        long nowTicks,
        bool collectCandidate,
        out bool evictedIdle,
        out (string Key, StateEntry Entry, int Priority, long Sequence)? candidate)
    {
        evictedIdle = false;
        candidate = null;
        if (!entry.TryAddRef())
        {
            return false;
        }

        var entered = false;
        try
        {
            entered = entry.State.Gate.Wait(0);
            if (!entered)
            {
                return false;
            }

            if (!IsEvictable(entry.State))
            {
                return false;
            }

            var lastTouchedTicks = entry.LastTouchedUtcTicks;
            var lastSequence = entry.LastSequence;
            var idleTicks = nowTicks - lastTouchedTicks;
            var idleThresholdTicks = entry.IsArchived
                ? _archivedIdleThreshold.Ticks
                : _idleEvictionThreshold.Ticks;
            if (idleTicks >= idleThresholdTicks)
            {
                evictedIdle = TryRetireEvictableUnderGate(key, entry);
                return evictedIdle;
            }

            if (collectCandidate)
            {
                var lastEventAtTicks = entry.State.LastEventAt.UtcTicks;
                var isColdEvent = lastEventAtTicks > 0
                    && nowTicks - lastEventAtTicks >= _idleEvictionThreshold.Ticks;
                var priority = entry.IsArchived ? 0 : isColdEvent ? 1 : 2;
                candidate = (key, entry, priority, lastSequence);
            }

            return true;
        }
        finally
        {
            if (entered)
            {
                entry.State.Gate.Release();
            }

            entry.ReleaseRef();
        }
    }

    private bool TryEvictCapacityCandidate(
        string key,
        StateEntry entry,
        long expectedSequence)
    {
        if (!entry.TryAddRef())
        {
            return false;
        }

        var entered = false;
        try
        {
            entered = entry.State.Gate.Wait(0);
            if (!entered)
            {
                return false;
            }

            if (entry.LastSequence != expectedSequence || !IsEvictable(entry.State))
            {
                return false;
            }

            return TryRetireEvictableUnderGate(key, entry);
        }
        finally
        {
            if (entered)
            {
                entry.State.Gate.Release();
            }

            entry.ReleaseRef();
        }
    }

    private bool TryRetireEvictableUnderGate(string key, StateEntry entry)
    {
        var digest = ComputePathDigest(key);
        lock (_pinGate)
        {
            if (_pinnedSources.ContainsKey(key))
            {
                return false;
            }

            if (!entry.TryRetireWhileHoldingSingleCallerRef())
            {
                return false;
            }

            _resurrectableSources[digest] = new ResurrectableSource(
                entry.State.ForkDeclared && entry.State.ForkPrefixComplete);
        }

        _states.TryRemove(new KeyValuePair<string, StateEntry>(key, entry));
        entry.ReleaseRef(); // Release map ownership ref; caller releases its ref after Gate.Release().
        Interlocked.Increment(ref _evictedStateCount);
        return true;
    }

    private static bool IsArchivedSourcePath(string sourcePath)
    {
        return sourcePath.EndsWith(".zst", StringComparison.OrdinalIgnoreCase);
    }

    private static PathDigest ComputePathDigest(string sourcePath)
    {
        var normalized = sourcePath.ToUpperInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return new PathDigest(
            BinaryPrimitives.ReadUInt64LittleEndian(hash.AsSpan(0, 8)),
            BinaryPrimitives.ReadUInt64LittleEndian(hash.AsSpan(8, 8)));
    }

    private async Task TryReconstructEvictedStateAsync(
        CodexSessionState state,
        string sourcePath,
        string incomingLine,
        long? incomingTokenOrdinal,
        CancellationToken cancellationToken)
    {
        if (BeforeReconstructAsync is { } beforeReconstruct)
        {
            await beforeReconstruct(sourcePath, cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();

        var allowImplicitForkCompletion =
            PendingResurrectionWasForkPrefixComplete(sourcePath);
        var checkpoint = await _repository.GetCheckpointAsync(sourcePath, cancellationToken);
        var hasDurableHistory = checkpoint is not null
            || await _repository.HasCurrentSessionForSourceAsync("codex", sourcePath, cancellationToken);
        if (!hasDurableHistory)
        {
            return;
        }

        if (checkpoint is { ByteOffset: 0 })
        {
            // Respect a zero confirmed boundary: no confirmed bytes exist to replay.
            return;
        }

        if (checkpoint is { ByteOffset: < 0 })
        {
            throw new IOException(
                $"Invalid negative checkpoint offset {checkpoint.ByteOffset} for '{Path.GetFileName(sourcePath)}'.");
        }

        var staged = CreateInitialState(sourcePath);
        try
        {
            var reconstructedAny = false;
            var readablePath = _fixture is null || _fixture.AllowsSourcePath(sourcePath)
                ? sourcePath
                : null;
            var isArchived = IsArchivedSourcePath(sourcePath);

            if (!isArchived)
            {
                if (checkpoint is not null)
                {
                    if (readablePath is null || !File.Exists(readablePath))
                    {
                        throw new IOException(
                            $"Confirmed source '{Path.GetFileName(sourcePath)}' is unavailable for reconstruction.");
                    }

                    var replay = await ReplayConfirmedPrefixFromDiskAsync(
                        staged,
                        sourcePath,
                        readablePath,
                        checkpoint.ByteOffset,
                        strictBoundary: true,
                        incomingLine: null,
                        incomingTokenOrdinal: null,
                        allowImplicitForkCompletion:
                            allowImplicitForkCompletion,
                        cancellationToken);
                    reconstructedAny = replay.ReconstructedAny;
                }
                else if (readablePath is not null && File.Exists(readablePath))
                {
                    var replay = await ReplayConfirmedPrefixFromDiskAsync(
                        staged,
                        sourcePath,
                        readablePath,
                        confirmedOffset: long.MaxValue,
                        strictBoundary: false,
                        incomingLine: incomingLine,
                        incomingTokenOrdinal: incomingTokenOrdinal,
                        allowImplicitForkCompletion:
                            allowImplicitForkCompletion,
                        cancellationToken);
                    reconstructedAny = replay.ReconstructedAny;
                }
            }
            else if (readablePath is not null
                     && RolloutLineReader.IsCompressedRollout(readablePath)
                     && File.Exists(readablePath))
            {
                var replay = await ReplayConfirmedPrefixFromDiskAsync(
                    staged,
                    sourcePath,
                    readablePath,
                    confirmedOffset: checkpoint?.ByteOffset ?? long.MaxValue,
                    strictBoundary: checkpoint is not null,
                    incomingLine: checkpoint is null ? incomingLine : null,
                    incomingTokenOrdinal: checkpoint is null ? incomingTokenOrdinal : null,
                    allowImplicitForkCompletion:
                        allowImplicitForkCompletion,
                    cancellationToken);
                reconstructedAny = replay.ReconstructedAny;
            }
            else if (!CanonicalSessionIdentity.IsFallback(staged.SessionId)
                     && CanonicalSessionIdentity.GetPageId(sourcePath) is null)
            {
                var dbTotal = await _repository.GetLatestTokenTotalAsync(
                    "codex",
                    staged.SessionId,
                    DateTimeOffset.MaxValue,
                    cancellationToken);
                if (dbTotal is not null)
                {
                    staged.PreviousTotalForDelta = dbTotal;
                    staged.TotalUsage = SelectHigherTotal(staged.TotalUsage, dbTotal);
                    reconstructedAny = true;
                }

                var dbProject = await _repository.GetSessionProjectPathAsync(
                    "codex",
                    staged.SessionId,
                    cancellationToken);
                if (!string.IsNullOrWhiteSpace(dbProject))
                {
                    staged.ProjectPath = dbProject;
                    staged.ProjectPathEvidenceRank = Math.Max(staged.ProjectPathEvidenceRank, 2);
                    reconstructedAny = true;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();

            if (reconstructedAny)
            {
                if (staged.ForkDeclared)
                {
                    if (allowImplicitForkCompletion)
                    {
                        // Carry forward the committed fork-prefix completion fact
                        // from the evicted or rolled-back checkpoint so a later
                        // rollback before commit cannot lose it.
                        staged.ForkPrefixComplete = true;
                        staged.CommittedForkPrefixComplete = true;
                    }
                    else if (staged.ForkPrefixComplete)
                    {
                        // Replay only reads the confirmed prefix before the
                        // durable checkpoint; completion reached within that
                        // prefix is already committed.
                        staged.CommittedForkPrefixComplete = true;
                    }
                }

                CopyReconstructedState(staged, state);
                Interlocked.Increment(ref _resurrectedStateCount);
            }
        }
        finally
        {
            staged.Gate.Dispose();
        }
    }

    private readonly record struct PrefixReplayOutcome(bool ReconstructedAny);

    private async Task<PrefixReplayOutcome> ReplayConfirmedPrefixFromDiskAsync(
        CodexSessionState staged,
        string sourcePath,
        string readablePath,
        long confirmedOffset,
        bool strictBoundary,
        string? incomingLine,
        long? incomingTokenOrdinal,
        bool allowImplicitForkCompletion,
        CancellationToken cancellationToken)
    {
        var warnings = new List<SchemaCompatibilityWarning>();
        var reconstructedAny = false;
        // Only a completed fork keeps the historical replay shortcut. Resuming
        // a known unfinished fork from its durable checkpoint must still resolve
        // and match the parent anchor instead of treating the confirmed prefix
        // as a completed copy.
        var fullSequentialReplayFromStart = allowImplicitForkCompletion;
        var seenTokenOrdinal = 0L;
        var nextLocalTokenOrdinal = 0L;
        var localTokenOrdinalProvable = true;
        var quarantinedConflicts =
            await _repository.GetQuarantinedSemanticConflictKeysAsync(
                "codex",
                cancellationToken);

        async ValueTask<bool> OnCompleteLineAsync(string candidateLine, CancellationToken ct)
        {
            var classification = CodexTokenEnvelopeClassifier.Classify(candidateLine);
            if (!strictBoundary)
            {
                if (incomingTokenOrdinal.HasValue)
                {
                    if (classification == CodexTokenEnvelopeClassification.Token)
                    {
                        if (seenTokenOrdinal >= incomingTokenOrdinal.Value)
                        {
                            return false;
                        }

                        seenTokenOrdinal++;
                    }
                }
                else if (incomingLine is not null
                         && string.Equals(candidateLine, incomingLine, StringComparison.Ordinal))
                {
                    return false;
                }
            }

            long? currentLocalTokenOrdinal = null;
            if (classification == CodexTokenEnvelopeClassification.Unclassifiable)
            {
                // Match collector ordinal accounting: an unclassifiable line
                // breaks the local ordinal chain for every following token.
                localTokenOrdinalProvable = false;
            }
            else if (classification == CodexTokenEnvelopeClassification.Token
                     && localTokenOrdinalProvable)
            {
                currentLocalTokenOrdinal = nextLocalTokenOrdinal;
                nextLocalTokenOrdinal++;
            }

            var applied = await ReplayReconstructionLineAsync(
                staged,
                sourcePath,
                candidateLine,
                classification,
                warnings,
                fullSequentialReplayFromStart,
                currentLocalTokenOrdinal,
                quarantinedConflicts,
                ct);
            if (applied.BrokeSequenceProof)
            {
                fullSequentialReplayFromStart = false;
            }

            if (applied.Applied)
            {
                reconstructedAny = true;
            }

            return true;
        }

        void OnAmbiguousOversizedLine()
        {
            localTokenOrdinalProvable = false;
            ClearTokenAnchor(staged);
            fullSequentialReplayFromStart = false;
        }

        if (RolloutLineReader.IsCompressedRollout(readablePath))
        {
            await StreamCompressedRolloutBeforeOffsetAsync(
                readablePath,
                confirmedOffset,
                strictBoundary,
                OnCompleteLineAsync,
                OnAmbiguousOversizedLine,
                cancellationToken);
        }
        else
        {
            await StreamPlainJsonlBeforeOffsetAsync(
                readablePath,
                confirmedOffset,
                strictBoundary,
                OnCompleteLineAsync,
                OnAmbiguousOversizedLine,
                AfterReconstructChunkReadAsync,
                cancellationToken);
        }

        return new PrefixReplayOutcome(reconstructedAny);
    }

    private static void CopyReconstructedState(
        CodexSessionState source,
        CodexSessionState target)
    {
        target.SessionId = source.SessionId;
        target.SessionIdentityLocked = source.SessionIdentityLocked;
        target.HasSeenValidSessionMeta = source.HasSeenValidSessionMeta;
        target.HasReportedSessionIdentityConflict = source.HasReportedSessionIdentityConflict;
        target.HasReportedFileNameIdentityMismatch = source.HasReportedFileNameIdentityMismatch;
        target.HasReportedInvalidSessionIdentity = source.HasReportedInvalidSessionIdentity;
        target.HasSeenCanonicalSessionMeta = source.HasSeenCanonicalSessionMeta;
        target.SawNonCanonicalSessionMetaBeforeCanonical = source.SawNonCanonicalSessionMetaBeforeCanonical;
        target.AwaitingCanonicalSessionMeta = source.AwaitingCanonicalSessionMeta;
        target.ForkAncestryConfigured = source.ForkAncestryConfigured;
        target.ForkDeclared = source.ForkDeclared;
        target.ForkPrefixComplete = source.ForkPrefixComplete;
        target.CommittedForkPrefixComplete = source.CommittedForkPrefixComplete;
        target.HasForkBootstrapGap = source.HasForkBootstrapGap;
        target.HasReportedForkBootstrapGap = source.HasReportedForkBootstrapGap;
        target.HasQuarantinedConflict = source.HasQuarantinedConflict;
        target.ForkedFromSessionId = source.ForkedFromSessionId;
        target.ParentSessionId = source.ParentSessionId;
        target.SessionKind = source.SessionKind;
        target.ThreadSource = source.ThreadSource;
        target.AgentNickname = source.AgentNickname;
        target.AgentRole = source.AgentRole;
        target.AgentPath = source.AgentPath;
        target.AgentDepth = source.AgentDepth;
        target.ForkAnchor = source.ForkAnchor;
        target.ForkAnchorTrusted = source.ForkAnchorTrusted;
        target.ProjectPath = source.ProjectPath;
        target.ProjectPathObservedAt = source.ProjectPathObservedAt;
        target.ProjectPathEvidenceRank = source.ProjectPathEvidenceRank;
        target.Model = source.Model;
        target.CliVersion = source.CliVersion;
        target.StartedAt = source.StartedAt;
        target.LastEventAt = source.LastEventAt;
        target.TotalUsage = source.TotalUsage;
        target.LastUsage = source.LastUsage;
        target.PreviousTotalForDelta = source.PreviousTotalForDelta;
        target.LastTokenEventAt = source.LastTokenEventAt;
        target.ContextWindow = source.ContextWindow;
        target.PrimaryQuota = source.PrimaryQuota;
        target.SecondaryQuota = source.SecondaryQuota;
        target.Coverage = source.Coverage;
    }

    private readonly record struct ReplayLineResult(bool Applied, bool BrokeSequenceProof);

    internal bool IsRecordedSemanticConflictLine(
        string sourcePath,
        string line,
        long? localTokenOrdinal,
        IReadOnlySet<(string LogicalEventKey, string Fingerprint)> quarantinedConflicts)
    {
        if (quarantinedConflicts.Count == 0)
        {
            return false;
        }

        ParsedTelemetryEvent? parsed;
        try
        {
            parsed = _parser.Parse(sourcePath, line, includeContent: false);
        }
        catch (Exception exception) when (
            exception is System.Text.Json.JsonException
                or FormatException
                or CodexSchemaDriftException)
        {
            return false;
        }

        if (parsed is null)
        {
            return false;
        }

        var entry = TryAcquireExistingEntry(sourcePath);
        if (entry is null)
        {
            var resolved = ResolveCanonicalSessionIdentity(sourcePath, null);
            return IsRecordedSemanticConflictCandidate(
                parsed,
                resolved.CanonicalSessionId,
                sourcePath,
                localTokenOrdinal,
                quarantinedConflicts);
        }

        var entered = false;
        try
        {
            entry.State.Gate.Wait();
            entered = true;
            if (!IsRecordedSemanticConflictCandidate(
                    parsed,
                    entry.State.SessionId,
                    sourcePath,
                    localTokenOrdinal,
                    quarantinedConflicts))
            {
                return false;
            }

            entry.State.HasQuarantinedConflict = true;
            return true;
        }
        finally
        {
            if (entered)
            {
                TouchEntry(entry);
                entry.State.Gate.Release();
            }

            entry.ReleaseRef();
        }
    }

    private static bool IsRecordedSemanticConflictCandidate(
        ParsedTelemetryEvent candidate,
        string sessionId,
        string sourcePath,
        long? localTokenOrdinal,
        IReadOnlySet<(string LogicalEventKey, string Fingerprint)> quarantinedConflicts)
    {
        var totalUsage = candidate.TotalTokenUsage;
        if (quarantinedConflicts.Count == 0
            || !string.Equals(candidate.Kind, "token_count", StringComparison.Ordinal)
            || totalUsage is null
            || !localTokenOrdinal.HasValue
            || localTokenOrdinal.Value < 0
            || string.IsNullOrWhiteSpace(sessionId)
            || sessionId.StartsWith("file-", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var logicalEventKey = EventKeyFactory.CreateLogicalToken(
            "codex",
            sessionId,
            CanonicalSessionIdentity.LedgerOrdinal(
                sourcePath,
                localTokenOrdinal.Value));
        var semanticFingerprint = EventKeyFactory.CreateTokenSemanticFingerprint(
            candidate.Timestamp,
            totalUsage,
            candidate.LastTokenUsage,
            candidate.ContextWindow);
        return quarantinedConflicts.Contains((logicalEventKey, semanticFingerprint));
    }

    private async Task<ReplayLineResult> ReplayReconstructionLineAsync(
        CodexSessionState state,
        string sourcePath,
        string candidateLine,
        CodexTokenEnvelopeClassification classification,
        ICollection<SchemaCompatibilityWarning> warnings,
        bool fullSequentialReplayFromStart,
        long? localTokenOrdinal,
        IReadOnlySet<(string LogicalEventKey, string Fingerprint)> quarantinedConflicts,
        CancellationToken cancellationToken)
    {
        if (classification == CodexTokenEnvelopeClassification.Unclassifiable)
        {
            ClearTokenAnchor(state);
            return new ReplayLineResult(Applied: false, BrokeSequenceProof: true);
        }

        ParsedTelemetryEvent? candidate;
        try
        {
            candidate = _parser.Parse(sourcePath, candidateLine, includeContent: false);
        }
        catch (Exception exception) when (
            exception is System.Text.Json.JsonException
                or FormatException
                or CodexSchemaDriftException)
        {
            if (classification == CodexTokenEnvelopeClassification.Token)
            {
                // Match live collector handling: a corrupt or schema-drifted token
                // envelope creates a durable gap and clears the cumulative anchor.
                ClearTokenAnchor(state);
                return new ReplayLineResult(Applied: false, BrokeSequenceProof: true);
            }

            return new ReplayLineResult(Applied: false, BrokeSequenceProof: false);
        }

        if (candidate is null)
        {
            if (classification == CodexTokenEnvelopeClassification.Token)
            {
                ClearTokenAnchor(state);
                return new ReplayLineResult(Applied: false, BrokeSequenceProof: true);
            }

            return new ReplayLineResult(Applied: false, BrokeSequenceProof: false);
        }

        if (classification == CodexTokenEnvelopeClassification.Token
            && !string.Equals(candidate.Kind, "token_count", StringComparison.Ordinal))
        {
            ClearTokenAnchor(state);
            return new ReplayLineResult(Applied: false, BrokeSequenceProof: true);
        }

        var advancesEventSequence = candidate.Timestamp >= state.LastEventAt;
        state.LastEventAt = candidate.Timestamp > state.LastEventAt
            ? candidate.Timestamp
            : state.LastEventAt;
        ApplyMetadata(state, candidate, advancesEventSequence, warnings);
        await ConfigureForkAncestryAsync(
            state,
            candidate,
            warnings,
            cancellationToken,
            fullSequentialReplayFromStart);
        if (!state.SessionIdentityLocked && candidate.Kind == "token_count")
        {
            state.SessionIdentityLocked = true;
        }

        if (candidate.Kind == "token_count" && candidate.TotalTokenUsage is not null)
        {
            if (IsRecordedSemanticConflictCandidate(
                    candidate,
                    state.SessionId,
                    sourcePath,
                    localTokenOrdinal,
                    quarantinedConflicts))
            {
                state.HasQuarantinedConflict = true;
                return new ReplayLineResult(Applied: true, BrokeSequenceProof: false);
            }

            if (!state.AwaitingCanonicalSessionMeta)
            {
                _ = PrepareForkToken(
                    state,
                    candidate.TotalTokenUsage,
                    candidate.LastTokenUsage);
            }

            var advancesSequence = candidate.Timestamp > state.LastTokenEventAt
                || (candidate.Timestamp == state.LastTokenEventAt
                    && (state.PreviousTotalForDelta is null
                        || candidate.TotalTokenUsage.ReportedTotalTokens
                        >= state.PreviousTotalForDelta.ReportedTotalTokens));
            state.TotalUsage = SelectHigherTotal(state.TotalUsage, candidate.TotalTokenUsage);
            if (advancesSequence)
            {
                state.LastUsage = candidate.LastTokenUsage ?? state.LastUsage;
                state.PreviousTotalForDelta = candidate.TotalTokenUsage;
                state.LastTokenEventAt = candidate.Timestamp;
                state.ContextWindow = candidate.ContextWindow ?? state.ContextWindow;
                state.PrimaryQuota = candidate.PrimaryQuota ?? state.PrimaryQuota;
                state.SecondaryQuota = candidate.SecondaryQuota ?? state.SecondaryQuota;
            }
        }
        else if (candidate.Kind == "token_count" && advancesEventSequence)
        {
            state.PrimaryQuota = candidate.PrimaryQuota ?? state.PrimaryQuota;
            state.SecondaryQuota = candidate.SecondaryQuota ?? state.SecondaryQuota;
        }

        return new ReplayLineResult(Applied: true, BrokeSequenceProof: false);
    }

    internal static async Task<IReadOnlyList<string>> ReadCompleteLinesBeforeOffsetAsync(
        string path,
        long endOffset,
        bool strictBoundary = true,
        CancellationToken cancellationToken = default)
    {
        var lines = new List<string>();
        if (RolloutLineReader.IsCompressedRollout(path))
        {
            await StreamCompressedRolloutBeforeOffsetAsync(
                path,
                endOffset,
                strictBoundary,
                onCompleteLine: (line, _) =>
                {
                    lines.Add(line);
                    return ValueTask.FromResult(true);
                },
                onAmbiguousOversizedLine: static () => { },
                cancellationToken);
        }
        else
        {
            await StreamPlainJsonlBeforeOffsetAsync(
                path,
                endOffset,
                strictBoundary,
                onCompleteLine: (line, _) =>
                {
                    lines.Add(line);
                    return ValueTask.FromResult(true);
                },
                onAmbiguousOversizedLine: static () => { },
                afterChunkReadAsync: null,
                cancellationToken);
        }

        return lines;
    }

    private static async Task StreamPlainJsonlBeforeOffsetAsync(
        string path,
        long endOffset,
        bool strictBoundary,
        Func<string, CancellationToken, ValueTask<bool>> onCompleteLine,
        Action onAmbiguousOversizedLine,
        Func<string, long, CancellationToken, Task>? afterChunkReadAsync,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (endOffset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(endOffset));
        }

        if (endOffset == 0)
        {
            return;
        }

        await using var stream = SharedJsonlReader.OpenShared(path);
        var streamLength = stream.Length;
        if (strictBoundary && streamLength < endOffset)
        {
            throw new IOException(
                $"Source '{Path.GetFileName(path)}' shortened to {streamLength} bytes before confirmed offset {endOffset}.");
        }

        var targetEnd = strictBoundary ? endOffset : Math.Min(endOffset, streamLength);
        if (targetEnd <= 0)
        {
            return;
        }

        var chunk = ArrayPool<byte>.Shared.Rent(ReconstructionChunkBytes);
        var lineBuffer = ArrayPool<byte>.Shared.Rent(ReconstructionChunkBytes);
        var lineLength = 0;
        var discardingOversized = false;
        var discardingNonToken = false;
        var stoppedEarly = false;
        var bytesReadTotal = 0L;

        try
        {
            while (bytesReadTotal < targetEnd && !stoppedEarly)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var toRead = checked((int)Math.Min(ReconstructionChunkBytes, targetEnd - bytesReadTotal));
                var read = await stream.ReadAsync(
                    chunk.AsMemory(0, toRead),
                    cancellationToken);
                if (read == 0)
                {
                    if (strictBoundary && bytesReadTotal < targetEnd)
                    {
                        throw new IOException(
                            $"Short read on '{Path.GetFileName(path)}': read {bytesReadTotal} of {targetEnd} confirmed bytes.");
                    }

                    break;
                }

                var offsetInChunk = 0;
                while (offsetInChunk < read && !stoppedEarly)
                {
                    var newlineIndex = Array.IndexOf(
                        chunk,
                        (byte)'\n',
                        offsetInChunk,
                        read - offsetInChunk);
                    var segmentLength = newlineIndex >= 0
                        ? newlineIndex - offsetInChunk
                        : read - offsetInChunk;

                    if (segmentLength > 0 && !discardingOversized)
                    {
                        if ((long)lineLength + segmentLength > MaximumReconstructionLineBytes)
                        {
                            var probeLen = Math.Min(OversizedHeadProbeBytes, lineLength + segmentLength);
                            var probe = ArrayPool<byte>.Shared.Rent(probeLen);
                            try
                            {
                                var fromLine = Math.Min(lineLength, probeLen);
                                if (fromLine > 0)
                                {
                                    lineBuffer.AsSpan(0, fromLine).CopyTo(probe);
                                }

                                var fromChunk = probeLen - fromLine;
                                if (fromChunk > 0)
                                {
                                    chunk.AsSpan(offsetInChunk, fromChunk).CopyTo(probe.AsSpan(fromLine));
                                }

                                discardingNonToken = SharedJsonlReader.IsNonTokenRecordHead(
                                    probe.AsSpan(0, probeLen));
                            }
                            finally
                            {
                                ArrayPool<byte>.Shared.Return(probe);
                            }

                            lineLength = 0;
                            discardingOversized = true;
                        }
                        else
                        {
                            var required = lineLength + segmentLength;
                            if (required > lineBuffer.Length)
                            {
                                var nextSize = lineBuffer.Length;
                                while (nextSize < required)
                                {
                                    nextSize = checked((int)Math.Min(
                                        MaximumReconstructionLineBytes,
                                        (long)nextSize * 2));
                                }

                                var expanded = ArrayPool<byte>.Shared.Rent(nextSize);
                                lineBuffer.AsSpan(0, lineLength).CopyTo(expanded);
                                ArrayPool<byte>.Shared.Return(lineBuffer);
                                lineBuffer = expanded;
                            }

                            chunk.AsSpan(offsetInChunk, segmentLength).CopyTo(lineBuffer.AsSpan(lineLength));
                            lineLength += segmentLength;
                        }
                    }

                    if (newlineIndex < 0)
                    {
                        break;
                    }

                    if (discardingOversized)
                    {
                        if (!discardingNonToken)
                        {
                            onAmbiguousOversizedLine();
                        }

                        discardingOversized = false;
                        discardingNonToken = false;
                    }
                    else
                    {
                        var effectiveLength = lineLength > 0 && lineBuffer[lineLength - 1] == (byte)'\r'
                            ? lineLength - 1
                            : lineLength;
                        lineLength = 0;
                        if (effectiveLength > 0)
                        {
                            var text = Encoding.UTF8.GetString(lineBuffer, 0, effectiveLength);
                            if (!string.IsNullOrWhiteSpace(text))
                            {
                                if (!await onCompleteLine(text, cancellationToken))
                                {
                                    stoppedEarly = true;
                                }
                            }
                        }
                    }

                    offsetInChunk = newlineIndex + 1;
                }

                bytesReadTotal += read;
                if (afterChunkReadAsync is not null && !stoppedEarly)
                {
                    await afterChunkReadAsync(path, bytesReadTotal, cancellationToken);
                }
            }

            // Never submit unterminated trailing bytes (without LF). If the confirmed
            // prefix ended inside an ambiguous oversized line, clear the token anchor.
            if (!stoppedEarly && discardingOversized && !discardingNonToken)
            {
                onAmbiguousOversizedLine();
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
            ArrayPool<byte>.Shared.Return(lineBuffer);
        }
    }

    private static async Task StreamCompressedRolloutBeforeOffsetAsync(
        string path,
        long endOffset,
        bool strictBoundary,
        Func<string, CancellationToken, ValueTask<bool>> onCompleteLine,
        Action onAmbiguousOversizedLine,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (endOffset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(endOffset));
        }

        if (endOffset == 0)
        {
            return;
        }

        var stoppedEarly = false;
        await using var reader = RolloutLineReader.Open(
            path,
            new RolloutReadOptions
            {
                EndOffset = strictBoundary ? endOffset : long.MaxValue,
                MaxLineBytes = MaximumReconstructionLineBytes,
                BufferBytes = ReconstructionChunkBytes,
                CompressedFinalLineIsComplete = true,
                OnOversizedLine = oversized =>
                {
                    if (oversized.RecordType is not ("compacted" or "response_item" or "turn_context"))
                    {
                        onAmbiguousOversizedLine();
                    }
                }
            });

        while (await reader.ReadLineAsync(cancellationToken) is { } rolloutLine)
        {
            if (string.IsNullOrWhiteSpace(rolloutLine.Text))
            {
                continue;
            }

            if (!await onCompleteLine(rolloutLine.Text, cancellationToken))
            {
                stoppedEarly = true;
                break;
            }
        }

        if (!stoppedEarly
            && reader.HasIncompleteOversizedTail
            && reader.IncompleteOversizedRecordType is not ("compacted" or "response_item" or "turn_context"))
        {
            onAmbiguousOversizedLine();
        }

        if (strictBoundary && !stoppedEarly && reader.Offset + reader.IncompleteTailBytes < endOffset)
        {
            throw new IOException(
                $"Compressed rollout '{Path.GetFileName(path)}' ended at decoded offset "
                + $"{reader.Offset + reader.IncompleteTailBytes} before confirmed offset {endOffset}.");
        }
    }

    private readonly record struct PathDigest(ulong High, ulong Low);

    private readonly record struct ResurrectableSource(bool WasForkPrefixComplete);

    private sealed class SourcePin(TelemetryIngestor owner, string sourcePath) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.UnpinSource(sourcePath);
            }
        }
    }

    private sealed class StateEntry
    {
        private const int RetiredBit = int.MinValue;
        private readonly TelemetryIngestor _owner;
        private int _refs = 1; // Map ownership starts at 1 ref.
        private long _lastTouchedUtcTicks;
        private long _lastSequence;

        public StateEntry(
            TelemetryIngestor owner,
            CodexSessionState state,
            long nowTicks,
            long sequence,
            bool isArchived)
        {
            _owner = owner;
            State = state;
            _lastTouchedUtcTicks = nowTicks;
            _lastSequence = sequence;
            IsArchived = isArchived;
        }

        public CodexSessionState State { get; }

        public bool IsArchived { get; }

        public bool ReconstructionChecked { get; set; }

        public long LastTouchedUtcTicks => Volatile.Read(ref _lastTouchedUtcTicks);

        public long LastSequence => Volatile.Read(ref _lastSequence);

        public bool IsUnreferenced => Volatile.Read(ref _refs) == 1;

        public void Touch(long nowTicks, long sequence)
        {
            Volatile.Write(ref _lastTouchedUtcTicks, nowTicks);
            Volatile.Write(ref _lastSequence, sequence);
        }

        public bool TryAddRef()
        {
            while (true)
            {
                var current = Volatile.Read(ref _refs);
                if (current <= 0)
                {
                    return false;
                }

                if (Interlocked.CompareExchange(ref _refs, current + 1, current) == current)
                {
                    return true;
                }
            }
        }

        public bool TryRetireWhileHoldingSingleCallerRef()
        {
            // Map holds 1 ref and the sweeper holds 1 ref (total 2). Setting RetiredBit
            // succeeds only when zero other callers hold or await this entry.
            return Interlocked.CompareExchange(ref _refs, RetiredBit | 2, 2) == 2;
        }

        public void RetireFromMap()
        {
            while (true)
            {
                var current = Volatile.Read(ref _refs);
                if ((current & RetiredBit) != 0)
                {
                    return;
                }

                var next = (current - 1) | RetiredBit;
                if (Interlocked.CompareExchange(ref _refs, next, current) == current)
                {
                    if ((next & ~RetiredBit) == 0)
                    {
                        DisposeGate();
                    }

                    return;
                }
            }
        }

        public void ReleaseRef()
        {
            var next = Interlocked.Decrement(ref _refs);
            if ((next & ~RetiredBit) == 0)
            {
                DisposeGate();
            }
        }

        private void DisposeGate()
        {
            State.Gate.Dispose();
            Interlocked.Increment(ref _owner._disposedGateCount);
        }
    }

    private async Task ConfigureForkAncestryAsync(
        CodexSessionState state,
        ParsedTelemetryEvent parsed,
        ICollection<SchemaCompatibilityWarning> compatibilityWarnings,
        CancellationToken cancellationToken,
        bool fullSequentialReplayFromStart)
    {
        if (parsed.Kind != "session_meta" || state.ForkAncestryConfigured)
        {
            return;
        }

        if (!CanonicalSessionIdentity.TryNormalize(parsed.SessionId, out var metadataSessionId)
            || !string.Equals(
                metadataSessionId,
                state.SessionId,
                StringComparison.OrdinalIgnoreCase))
        {
            // Copied ancestor metadata can precede the canonical child metadata.
            // It must not lock the child's lineage configuration.
            return;
        }

        state.ForkAncestryConfigured = true;
        var isSubagent = string.Equals(
            parsed.SessionKind,
            "subagent",
            StringComparison.OrdinalIgnoreCase);
        if (parsed.ForkAncestryAmbiguous)
        {
            state.ForkDeclared = true;
            state.ParentSessionId = null;
            state.SessionKind = isSubagent ? "subagent" : "fork_ambiguous";
            state.HasForkBootstrapGap = true;
            AddForkGapWarning(state, compatibilityWarnings);
            return;
        }

        if (!CanonicalSessionIdentity.TryNormalize(parsed.ForkedFromSessionId, out var parentSessionId)
            || string.Equals(
                parentSessionId,
                state.SessionId,
                StringComparison.OrdinalIgnoreCase))
        {
            if (state.SawNonCanonicalSessionMetaBeforeCanonical)
            {
                // A copied identity was observed before the canonical metadata, but
                // the canonical record did not provide a usable parent. There is no
                // safe boundary from which exact child deltas can begin.
                state.ForkDeclared = true;
                state.ParentSessionId = null;
                state.SessionKind = isSubagent ? "subagent" : "fork_ambiguous";
                state.HasForkBootstrapGap = true;
                AddForkGapWarning(state, compatibilityWarnings);
            }
            else if (isSubagent)
            {
                // A sub-agent declaration without a usable direct parent is still
                // a child session, but its inherited prefix cannot be attributed.
                state.ForkDeclared = true;
                state.ParentSessionId = null;
                state.SessionKind = "subagent";
                state.HasForkBootstrapGap = true;
                AddForkGapWarning(state, compatibilityWarnings);
            }
            else
            {
                state.ParentSessionId = null;
                state.SessionKind = "root";
            }

            return;
        }

        state.ForkDeclared = true;
        state.ForkedFromSessionId = parentSessionId;
        state.ParentSessionId = parentSessionId;
        state.SessionKind = isSubagent ? "subagent" : "fork";
        await InheritMoreSpecificParentProjectAsync(
            state,
            parentSessionId,
            parsed.Timestamp,
            cancellationToken);
        if (fullSequentialReplayFromStart
            && state.SawNonCanonicalSessionMetaBeforeCanonical
            && state.PreviousTotalForDelta is not null)
        {
            // A schema-v4 replay is the only path that can prove every byte from
            // the beginning of this child rollout was processed in file order.
            // The final cumulative token total before the canonical child metadata
            // is therefore the inherited prefix boundary, independent of whether
            // the parent rollout is indexed or its terminal anchor is still in the
            // bounded tail window.
            state.ForkAnchor = state.PreviousTotalForDelta;
            state.ForkAnchorTrusted = true;
            state.ForkPrefixComplete = true;
            state.HasForkBootstrapGap = false;
            return;
        }

        var parentSourcePath = await _repository.GetSessionSourcePathAsync(
            "codex",
            parentSessionId,
            cancellationToken);
        if (parentSourcePath is not null
            && (_fixture is null || _fixture.AllowsSourcePath(parentSourcePath)) && File.Exists(parentSourcePath))
        {
            var checkpoint = await _repository.GetCheckpointAsync(
                parentSourcePath,
                cancellationToken);
            var marker = await _repository.GetSourceContinuityMarkerAsync(
                "collector",
                parentSourcePath,
                cancellationToken);
            var parentFile = new FileInfo(parentSourcePath);
            if (checkpoint is not null
                && marker is not null
                && checkpoint.PendingReason is null
                && checkpoint.ByteOffset == checkpoint.FileLength
                && checkpoint.ByteOffset == parentFile.Length
                && checkpoint.LastWriteAt.UtcDateTime == parentFile.LastWriteTimeUtc
                && marker.ByteOffset == checkpoint.ByteOffset)
            {
                state.ForkAnchor = await _repository.GetLatestTokenTotalAsync(
                    "codex",
                    parentSessionId,
                    parsed.Timestamp,
                    cancellationToken);
                if (state.ForkAnchor is not null)
                {
                    state.ForkAnchorTrusted =
                        await IsTerminalParentAnchorTrustedAsync(
                            parentSourcePath,
                            checkpoint,
                            marker,
                            parsed.Timestamp,
                            state.ForkAnchor,
                            cancellationToken);
                }
            }
        }

        if (!state.ForkAnchorTrusted)
        {
            state.HasForkBootstrapGap = true;
            AddForkGapWarning(state, compatibilityWarnings);
        }
    }

    private async Task InheritMoreSpecificParentProjectAsync(
        CodexSessionState state,
        string parentSessionId,
        DateTimeOffset observedAt,
        CancellationToken cancellationToken)
    {
        var parentProjectPath = await _repository.GetSessionProjectPathAsync(
            "codex",
            parentSessionId,
            cancellationToken);
        if (string.IsNullOrWhiteSpace(parentProjectPath))
        {
            return;
        }

        var normalizedParent = ProjectIdentityResolver.NormalizeObservedPathForComparison(
            parentProjectPath);
        if (!string.IsNullOrWhiteSpace(state.ProjectPath))
        {
            var normalizedChild =
                ProjectIdentityResolver.NormalizeObservedPathForComparison(state.ProjectPath);
            if (!IsSamePathOrMoreSpecificDescendant(normalizedChild, normalizedParent)
                || string.Equals(
                    normalizedChild,
                    normalizedParent,
                    StringComparison.Ordinal))
            {
                return;
            }
        }

        state.ProjectPath = parentProjectPath;
        state.ProjectPathEvidenceRank = Math.Max(state.ProjectPathEvidenceRank, 2);
        state.ProjectPathObservedAt = observedAt;
    }

    private async Task<bool> IsTerminalParentAnchorTrustedAsync(
        string parentSourcePath,
        CollectorCheckpoint checkpoint,
        SourceContinuityMarker marker,
        DateTimeOffset childMetadataTimestamp,
        TokenUsage repositoryAnchor,
        CancellationToken cancellationToken)
    {
        try
        {
            var before = new FileInfo(_fixture?.RequireSourcePath(parentSourcePath) ?? parentSourcePath);
            before.Refresh();
            if (!MatchesCheckpointGeneration(before, checkpoint)
                || marker.ByteOffset != checkpoint.ByteOffset)
            {
                return false;
            }

            var beforeVerification =
                await SourceContinuityFingerprint.VerifyAsync(
                    _fixture?.RequireSourcePath(parentSourcePath) ?? parentSourcePath,
                    checkpoint.ByteOffset,
                    marker.Fingerprint,
                    verifyAllBlocks: true,
                    cancellationToken);
            if (beforeVerification.Status
                == SourceContinuityVerificationStatus.LegacyMatch)
            {
                // A legacy marker is promoted only while it still describes the
                // exact checkpoint generation. The v2 block map then becomes
                // the proof used by this fork bootstrap.
                var upgradedFingerprint =
                    await SourceContinuityFingerprint.ComputeAsync(
                        _fixture?.RequireSourcePath(parentSourcePath) ?? parentSourcePath,
                        checkpoint.ByteOffset,
                        cancellationToken);
                var afterUpgrade = new FileInfo(parentSourcePath);
                afterUpgrade.Refresh();
                var currentMarker =
                    await _repository.GetSourceContinuityMarkerAsync(
                        "collector",
                        parentSourcePath,
                        cancellationToken);
                if (before.Length != afterUpgrade.Length
                    || before.LastWriteTimeUtc != afterUpgrade.LastWriteTimeUtc
                    || !MatchesCheckpointGeneration(afterUpgrade, checkpoint)
                    || currentMarker != marker)
                {
                    return false;
                }

                marker = marker with
                {
                    Fingerprint = upgradedFingerprint,
                    UpdatedAt = DateTimeOffset.UtcNow
                };
                await _repository.UpsertSourceContinuityMarkerAsync(
                    marker,
                    cancellationToken);
            }
            else if (beforeVerification.Status
                     != SourceContinuityVerificationStatus.Match
                     || !SourceContinuityFingerprint.IsVersion2(
                         marker.Fingerprint))
            {
                return false;
            }

            var tailLines = await SharedJsonlReader.ReadTailLinesAsync(
                _fixture?.RequireSourcePath(parentSourcePath) ?? parentSourcePath,
                ForkAnchorTailBytes,
                cancellationToken);
            TokenUsage? terminalTailAnchor = null;
            for (var index = tailLines.Count - 1; index >= 0; index--)
            {
                var line = tailLines[index];
                if (!line.Contains("token_count", StringComparison.Ordinal))
                {
                    continue;
                }

                ParsedTelemetryEvent? candidate;
                try
                {
                    candidate = _parser.Parse(
                        parentSourcePath,
                        line,
                        includeContent: false);
                }
                catch (Exception exception) when (
                    exception is System.Text.Json.JsonException
                        or FormatException
                        or CodexSchemaDriftException)
                {
                    return false;
                }

                if (candidate?.Kind == "token_count"
                    && candidate.TotalTokenUsage is not null
                    && candidate.Timestamp <= childMetadataTimestamp)
                {
                    terminalTailAnchor = candidate.TotalTokenUsage;
                    break;
                }
            }

            if (terminalTailAnchor is null
                || terminalTailAnchor != repositoryAnchor)
            {
                return false;
            }

            var after = new FileInfo(parentSourcePath);
            after.Refresh();
            if (before.Length != after.Length
                || before.LastWriteTimeUtc != after.LastWriteTimeUtc
                || !MatchesCheckpointGeneration(after, checkpoint))
            {
                return false;
            }

            var markerAfterRead =
                await _repository.GetSourceContinuityMarkerAsync(
                    "collector",
                    parentSourcePath,
                    cancellationToken);
            if (markerAfterRead != marker)
            {
                return false;
            }

            var afterVerification =
                await SourceContinuityFingerprint.VerifyAsync(
                    _fixture?.RequireSourcePath(parentSourcePath) ?? parentSourcePath,
                    checkpoint.ByteOffset,
                    marker.Fingerprint,
                    verifyAllBlocks: false,
                    cancellationToken);
            return afterVerification.Status
                == SourceContinuityVerificationStatus.Match;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool MatchesCheckpointGeneration(
        FileInfo file,
        CollectorCheckpoint checkpoint)
    {
        return checkpoint.PendingReason is null
            && checkpoint.ByteOffset == checkpoint.FileLength
            && checkpoint.ByteOffset == file.Length
            && checkpoint.LastWriteAt.UtcDateTime == file.LastWriteTimeUtc;
    }

    private static bool PrepareForkToken(
        CodexSessionState state,
        TokenUsage observed,
        TokenUsage? lastUsage)
    {
        if (!state.ForkDeclared || state.ForkPrefixComplete)
        {
            return false;
        }

        if (state.ForkAnchor is null || !state.ForkAnchorTrusted)
        {
            return true;
        }

        if (observed == state.ForkAnchor)
        {
            state.PreviousTotalForDelta = state.ForkAnchor;
            state.ForkPrefixComplete = true;
            state.HasForkBootstrapGap = false;

            return true;
        }

        if (observed.IsMonotonicFrom(state.ForkAnchor)
            && observed.ReportedTotalTokens > state.ForkAnchor.ReportedTotalTokens
            && observed.DeltaFrom(state.ForkAnchor) == lastUsage)
        {
            // The copied prefix was already fully materialized before the first
            // observed child token, which is exactly one turn on top of the
            // inherited parent anchor. A child that counts from zero can
            // overtake a small parent total later; seeding there merged two
            // unrelated counters into one inflated exact delta.
            state.PreviousTotalForDelta = state.ForkAnchor;
            state.ForkPrefixComplete = true;
            state.HasForkBootstrapGap = false;

            return false;
        }

        return true;
    }

    private static bool ShouldSuppressForkObservation(CodexSessionState state)
    {
        return !state.SessionIdentityLocked
               || state.AwaitingCanonicalSessionMeta
               || (state.ForkDeclared && !state.ForkPrefixComplete);
    }

    private static void AddForkGapWarning(
        CodexSessionState state,
        ICollection<SchemaCompatibilityWarning> compatibilityWarnings)
    {
        if (state.HasReportedForkBootstrapGap)
        {
            return;
        }

        compatibilityWarnings.Add(
            new SchemaCompatibilityWarning(
                "session_meta",
                "payload.forked_from_id",
                "The declared fork parent anchor was unavailable or ambiguous; bootstrap usage was retained only as a partial baseline.")
            {
                DegradesCompatibility = false
            });
        state.HasReportedForkBootstrapGap = true;
    }

    private static void ApplyMetadata(
        CodexSessionState state,
        ParsedTelemetryEvent parsed,
        bool advancesEventSequence,
        ICollection<SchemaCompatibilityWarning> compatibilityWarnings)
    {
        if (parsed.Kind == "session_meta")
        {
            var identity = ResolveCanonicalSessionIdentity(
                state.SourcePath,
                parsed.SessionId);
            if (identity.MetadataSessionId is not { } incomingSessionId)
            {
                if (!state.HasReportedInvalidSessionIdentity)
                {
                    compatibilityWarnings.Add(
                        new SchemaCompatibilityWarning(
                            "session_meta",
                            "payload.id",
                            "A session identity was missing or invalid; the deterministic canonical identity was retained."));
                    state.HasReportedInvalidSessionIdentity = true;
                }

                return;
            }

            if (!state.SessionIdentityLocked)
            {
                state.SessionId = incomingSessionId;
                state.SessionIdentityLocked = true;
                state.HasSeenValidSessionMeta = true;
                state.HasSeenCanonicalSessionMeta = true;
                state.AwaitingCanonicalSessionMeta = false;
            }
            else if (state.FileNameSessionId is not null
                     && !state.HasSeenValidSessionMeta)
            {
                state.HasSeenValidSessionMeta = true;
                if (identity.MetadataMismatch
                    && !state.HasReportedFileNameIdentityMismatch)
                {
                    compatibilityWarnings.Add(
                        new SchemaCompatibilityWarning(
                            "session_meta",
                            "payload.id",
                            "The first valid session identity differed from the canonical rollout filename identity; the filename identity was retained.")
                        {
                            DegradesCompatibility = false
                        });
                    state.HasReportedFileNameIdentityMismatch = true;
                    state.HasReportedSessionIdentityConflict = true;
                    state.SawNonCanonicalSessionMetaBeforeCanonical = true;
                    state.AwaitingCanonicalSessionMeta = true;
                    return;
                }

                state.HasSeenCanonicalSessionMeta = true;
                state.AwaitingCanonicalSessionMeta = false;
            }
            else if (!string.Equals(
                         state.SessionId,
                         incomingSessionId,
                         StringComparison.OrdinalIgnoreCase))
            {
                if (!state.HasReportedSessionIdentityConflict)
                {
                    compatibilityWarnings.Add(
                        new SchemaCompatibilityWarning(
                            "session_meta",
                            "payload.id",
                            "A later copied or ancestor session identity differed from the canonical identity for this source file and was ignored.")
                        {
                            DegradesCompatibility = false
                        });
                    state.HasReportedSessionIdentityConflict = true;
                }

                // The conflicting metadata belongs to copied/fork history. Ignore its
                // cwd/version/start fields too, but continue ingesting following events.
                if (!state.HasSeenCanonicalSessionMeta)
                {
                    state.SawNonCanonicalSessionMetaBeforeCanonical = true;
                    state.AwaitingCanonicalSessionMeta = true;
                }

                return;
            }
            else
            {
                state.HasSeenCanonicalSessionMeta = true;
                state.AwaitingCanonicalSessionMeta = false;
            }
        }

        if (parsed.Kind == "session_meta")
        {
            state.ThreadSource = parsed.ThreadSource ?? state.ThreadSource;
            state.AgentNickname = parsed.AgentNickname ?? state.AgentNickname;
            state.AgentRole = parsed.AgentRole ?? state.AgentRole;
            state.AgentPath = parsed.AgentPath ?? state.AgentPath;
            state.AgentDepth = parsed.AgentDepth ?? state.AgentDepth;
        }

        var suppressForkPrefixMetadata =
            parsed.Kind != "session_meta"
            && ShouldSuppressForkObservation(state);
        if (!suppressForkPrefixMetadata)
        {
            ApplyProjectPathMetadata(state, parsed);
        }

        if (!suppressForkPrefixMetadata
            && advancesEventSequence
            && !string.IsNullOrWhiteSpace(parsed.Model))
        {
            state.Model = parsed.Model;
        }

        if (!string.IsNullOrWhiteSpace(parsed.CliVersion))
        {
            state.CliVersion = parsed.CliVersion;
        }

        if (parsed.Kind == "session_meta")
        {
            state.StartedAt = state.StartedAt is null || parsed.Timestamp < state.StartedAt
                ? parsed.Timestamp
                : state.StartedAt;
        }

        if (!suppressForkPrefixMetadata
            && advancesEventSequence
            && parsed.Kind != "token_count"
            && parsed.ContextWindow is not null)
        {
            state.ContextWindow = parsed.ContextWindow;
        }
    }

    private static void ApplyProjectPathMetadata(
        CodexSessionState state,
        ParsedTelemetryEvent parsed)
    {
        if (state.AwaitingCanonicalSessionMeta
            || string.IsNullOrWhiteSpace(parsed.ProjectPath))
        {
            return;
        }

        var evidenceRank = parsed.Kind switch
        {
            "tool_call" => 3,
            "session_meta" => 2,
            "turn_context" => 1,
            _ => 0
        };
        if (evidenceRank == 0)
        {
            return;
        }

        var incomingPath = ProjectIdentityResolver.NormalizeObservedPathForComparison(
            parsed.ProjectPath);
        var currentPath = string.IsNullOrWhiteSpace(state.ProjectPath)
            ? null
            : ProjectIdentityResolver.NormalizeObservedPathForComparison(state.ProjectPath);
        if (parsed.Kind == "tool_call"
            && currentPath is not null
            && !IsSamePathOrMoreSpecificDescendant(currentPath, incomingPath))
        {
            // A tool may execute in a temporary directory or a neighboring
            // repository. Preserve that per-call workdir on the tool event, but do
            // not let it permanently reassign an already attributed session.
            return;
        }

        var shouldUpdate = evidenceRank > state.ProjectPathEvidenceRank;
        if (evidenceRank == state.ProjectPathEvidenceRank)
        {
            shouldUpdate = parsed.Timestamp > state.ProjectPathObservedAt;
            if (parsed.Timestamp == state.ProjectPathObservedAt)
            {
                shouldUpdate = StringComparer.Ordinal.Compare(
                    incomingPath,
                    currentPath ?? string.Empty) > 0;
            }
        }

        if (!shouldUpdate)
        {
            return;
        }

        state.ProjectPath = parsed.ProjectPath;
        state.ProjectPathObservedAt = parsed.Timestamp;
        state.ProjectPathEvidenceRank = evidenceRank;
    }

    private static bool IsSamePathOrMoreSpecificDescendant(
        string currentPath,
        string incomingPath)
    {
        if (string.Equals(currentPath, incomingPath, StringComparison.Ordinal))
        {
            return true;
        }

        if (incomingPath.Length <= currentPath.Length
            || !incomingPath.StartsWith(currentPath, StringComparison.Ordinal))
        {
            return false;
        }

        if (currentPath.EndsWith(Path.DirectorySeparatorChar)
            || currentPath.EndsWith(Path.AltDirectorySeparatorChar))
        {
            return true;
        }

        var boundary = incomingPath[currentPath.Length];
        return boundary == Path.DirectorySeparatorChar
               || boundary == Path.AltDirectorySeparatorChar;
    }

    private static TokenUsage SelectHigherTotal(TokenUsage current, TokenUsage candidate)
    {
        return candidate.ReportedTotalTokens >= current.ReportedTotalTokens ? candidate : current;
    }

    private static TokenUsage? GetRecoverableLastUsage(
        TokenUsage? last,
        TokenUsage total)
    {
        return last is not null
               && IsValid(last)
               && total.IsMonotonicFrom(last)
            ? last
            : null;
    }

    private static bool IsValid(TokenUsage usage)
    {
        return usage.InputTokens >= 0
            && usage.CachedInputTokens >= 0
            && usage.CacheWriteInputTokens >= 0
            && usage.OutputTokens >= 0
            && usage.ReasoningOutputTokens >= 0
            && usage.ReportedTotalTokens >= 0;
    }

    private static bool IsZero(TokenUsage usage)
    {
        return usage.InputTokens == 0
            && usage.CachedInputTokens == 0
            && usage.CacheWriteInputTokens == 0
            && usage.OutputTokens == 0
            && usage.ReasoningOutputTokens == 0
            && usage.ReportedTotalTokens == 0;
    }

    private static string MergeCoverage(string current, string candidate)
    {
        static int Rank(string value) => value switch
        {
            "live_exact" => 4,
            "full_history" => 3,
            "canonical_metadata" => 2,
            "tail_snapshot" => 1,
            _ => 0
        };

        return Rank(candidate) >= Rank(current) ? candidate : current;
    }

    internal static CanonicalSessionIdentityDecision ResolveCanonicalSessionIdentity(
        string path,
        string? metadataSessionId)
    {
        return CanonicalSessionIdentity.Resolve(path, metadataSessionId);
    }
}
