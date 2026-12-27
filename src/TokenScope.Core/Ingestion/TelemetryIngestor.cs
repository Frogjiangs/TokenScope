using System.Collections.Concurrent;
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

    private readonly CodexEventParser _parser;
    private readonly TelemetryRepository _repository;
    private readonly FixtureSources? _fixture;
    private readonly ConcurrentDictionary<string, CodexSessionState> _states =
        new(StringComparer.OrdinalIgnoreCase);

    public TelemetryIngestor(CodexEventParser parser, TelemetryRepository repository,
        FixtureSources? fixture = null)
    {
        _parser = parser;
        _repository = repository;
        _fixture = fixture;
    }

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

        var state = _states.GetOrAdd(
            sourcePath,
            static path =>
            {
                var identity = ResolveCanonicalSessionIdentity(path, null);
                return new CodexSessionState
                {
                    SourcePath = path,
                    SessionId = identity.CanonicalSessionId,
                    FileNameSessionId = identity.FileNameSessionId,
                    SessionIdentityLocked = identity.FileNameSessionId is not null,
                    LastEventAt = DateTimeOffset.MinValue
                };
            });

        await state.Gate.WaitAsync(cancellationToken);
        try
        {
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
                // its cumulative anchor or mutable session projection.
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
            state.Gate.Release();
        }
    }

    // Scheduling only. A cold, changing or ambiguous session keeps FIFO
    // ordering. Do not resolve the project or block on a background reader.
    internal string? EstablishedRootId(string sourcePath)
    {
        if (!_states.TryGetValue(sourcePath, out var state) || !state.Gate.Wait(0))
            return null;
        try
        {
            return state is { SessionIdentityLocked: true, HasSeenCanonicalSessionMeta: true,
                AwaitingCanonicalSessionMeta: false, ForkAncestryConfigured: true,
                ForkDeclared: false, ParentSessionId: null, SessionKind: "root",
                HasReportedSessionIdentityConflict: false, HasReportedFileNameIdentityMismatch: false }
                ? state.FileNameSessionId : null;
        }
        finally
        {
            state.Gate.Release();
        }
    }

    public SessionSnapshot? GetSessionSnapshot(string sourcePath)
    {
        if (!_states.TryGetValue(sourcePath, out var state))
        {
            return null;
        }

        state.Gate.Wait();
        try
        {
            return state.ToSnapshot();
        }
        finally
        {
            state.Gate.Release();
        }
    }

    public async Task<bool> PersistSessionSnapshotAsync(
        string sourcePath,
        CancellationToken cancellationToken = default)
    {
        if (!_states.TryGetValue(sourcePath, out var state))
        {
            return false;
        }

        await state.Gate.WaitAsync(cancellationToken);
        try
        {
            await _repository.UpsertSessionAsync(
                state.ToSnapshot(),
                cancellationToken);
            return true;
        }
        finally
        {
            state.Gate.Release();
        }
    }

    public bool HasTokenAnchor(string sourcePath)
    {
        if (!_states.TryGetValue(sourcePath, out var state))
        {
            return false;
        }

        state.Gate.Wait();
        try
        {
            return state.PreviousTotalForDelta is not null;
        }
        finally
        {
            state.Gate.Release();
        }
    }

    public void ResetSourceState(string sourcePath)
    {
        _states.TryRemove(sourcePath, out _);
    }

    public void ResetTokenAnchor(string sourcePath)
    {
        if (!_states.TryGetValue(sourcePath, out var state))
        {
            return;
        }

        state.Gate.Wait();
        try
        {
            state.TotalUsage = TokenUsage.Empty;
            state.LastUsage = null;
            state.PreviousTotalForDelta = null;
            state.LastTokenEventAt = DateTimeOffset.MinValue;
            state.ContextWindow = null;
            state.PrimaryQuota = null;
            state.SecondaryQuota = null;
        }
        finally
        {
            state.Gate.Release();
        }
    }

    public void MarkTrustedAppendBoundary(string sourcePath)
    {
        if (!_states.TryGetValue(sourcePath, out var state))
        {
            return;
        }

        state.Gate.Wait();
        try
        {
            if (state.ForkDeclared)
            {
                // The old durable checkpoint and its continuity fingerprint prove
                // that every subsequent byte is child-local. Historical fork usage
                // remains partial, but new appends can safely resume from the seeded
                // cumulative token anchor (or establish a new baseline if none exists).
                state.ForkPrefixComplete = true;
            }
        }
        finally
        {
            state.Gate.Release();
        }
    }

    internal bool TrySeedTrustedRootTokenAnchor(
        string sourcePath,
        string sessionId,
        TokenUsage previousTotal,
        TokenUsage? lastUsage,
        long? contextWindow)
    {
        if (!_states.TryGetValue(sourcePath, out var state))
        {
            return false;
        }

        state.Gate.Wait();
        try
        {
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
            state.Gate.Release();
        }
    }

    public async Task<bool> CompleteForkBootstrapAsync(
        string sourcePath,
        CancellationToken cancellationToken = default,
        bool persistSessionObservation = true)
    {
        if (!_states.TryGetValue(sourcePath, out var state))
        {
            return false;
        }

        await state.Gate.WaitAsync(cancellationToken);
        try
        {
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
            state.Gate.Release();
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
