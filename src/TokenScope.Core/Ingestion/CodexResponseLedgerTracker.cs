using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TokenScope.Core.Domain;
using TokenScope.Core.Parsing;

namespace TokenScope.Core.Ingestion;

/// <summary>Rows produced by one tracker pass, written in one transaction.</summary>
internal sealed class CodexResponseLedgerBatch
{
    public List<CodexResponseLedgerEntry> Responses { get; } = new();
    public List<CodexResponseTurnContext> TurnContexts { get; } = new();
    public List<CodexResponseCompaction> Compactions { get; } = new();
    public List<CodexResponseTokenPair> Pairs { get; } = new();

    public bool IsEmpty =>
        Responses.Count == 0 && TurnContexts.Count == 0 && Compactions.Count == 0 && Pairs.Count == 0;
}

/// <summary>
/// Reads one Codex rollout file in byte order and turns every own
/// <c>token_usage_record</c> into one ledger row. The same tracker is used for
/// live tailing and for historical backfill, so a response is described the
/// same way no matter when it is read.
///
/// Evidence kept per response (resolution happens in SQL, see
/// <c>TelemetryRepository.BuildCodexResponseUsageSql</c>):
/// the record's own model, the same turn's turn_context model if it was
/// already seen in this file, and the thread settings frozen for the turn
/// (latest own thread_settings_applied before the turn's first response).
///
/// Copied history in fork / sub-agent rollouts is excluded by the owner
/// session_meta's <c>subagent_history_start_ordinal</c>; a record whose
/// thread is not the file owner is rejected and counted.
/// </summary>
internal sealed class CodexResponseLedgerTracker
{
    private const int EnvelopeProbeChars = 4096;
    private const int CandidateHeadBytes = 512;

    private static readonly string[] CandidateMarkers =
    [
        "\"token_usage_record\"",
        "\"turn_context\"",
        "\"thread_settings_applied\"",
        "\"token_count\"",
        "\"session_meta\"",
        "\"compacted\"",
        "\"context_compacted\""
    ];

    // Byte markers of the record kinds decoded by the ledger (the payload
    // type of event_msg records sits in the first few hundred bytes).
    private static readonly byte[][] CandidateMarkerBytes =
    [
        "\"token_usage_record\""u8.ToArray(),
        "\"turn_context\""u8.ToArray(),
        "\"thread_settings_applied\""u8.ToArray(),
        "\"token_count\""u8.ToArray(),
        "\"session_meta\""u8.ToArray(),
        "\"context_compacted\""u8.ToArray()
    ];

    private static readonly byte[] CompactedMarkerBytes = "\"compacted\""u8.ToArray();

    private readonly Dictionary<string, string?> _turnContextModels =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, CodexTurnSettingsSnapshot?> _turnSettings =
        new(StringComparer.Ordinal);
    private bool _ownerMetadataSeen;
    private long? _historyStartOrdinal;
    private CodexTurnSettingsSnapshot? _latestSettings;
    private string? _lastRecordResponseId;
    private string? _lastRecordIssuer;
    private TokenUsage? _pendingPairUsage;
    private bool _tokenCountSinceLastRecord;

    public CodexResponseLedgerTracker(string sourcePath)
    {
        SourcePath = sourcePath;
        OwnerSessionId = CanonicalSessionIdentity.Resolve(sourcePath, null).CanonicalSessionId;
    }

    public string SourcePath { get; }

    public string OwnerSessionId { get; private set; }

    public string SessionKind { get; private set; } = "root";

    public string? ParentSessionId { get; private set; }

    public string? ModelProvider { get; private set; }

    public string? Originator { get; private set; }

    /// <summary>
    /// Decoded byte offset just after the last line consumed for this file
    /// (the shared reader's resume point).
    /// </summary>
    public long ProcessedOffset { get; set; }

    public CodexResponseLedgerFileStats Stats { get; } = new();

    /// <summary>
    /// Byte-level prefilter for the shared rollout reader: only lines that can
    /// be ledger evidence are decoded. A top-level <c>compacted</c> record (a
    /// history replacement, often megabytes) is not decoded; it is reported
    /// through <paramref name="onCompacted"/> so its position among the
    /// returned lines is kept.
    /// </summary>
    public static bool IsCandidateLine(ReadOnlySpan<byte> utf8Line, Action onCompacted)
    {
        var head = utf8Line[..Math.Min(utf8Line.Length, CandidateHeadBytes)];
        foreach (var marker in CandidateMarkerBytes)
        {
            if (head.IndexOf(marker) >= 0)
            {
                return true;
            }
        }

        if (head.IndexOf(CompactedMarkerBytes) >= 0
            && string.Equals(TopLevelType(head), "compacted", StringComparison.Ordinal))
        {
            onCompacted();
        }

        return false;
    }

    /// <summary>A top-level compacted record that the prefilter did not decode.</summary>
    public void ProcessCompactedMarker(CodexResponseLedgerBatch batch) =>
        ApplyCompactionMarker("compacted", new Envelope(null, null, "compacted", null), batch);

    public void ProcessLine(string line, long lineOffset, CodexResponseLedgerBatch batch)
    {
        if (!MightBeCandidate(line))
        {
            return;
        }

        if (!TryReadEnvelope(line, out var envelope))
        {
            return;
        }

        if (envelope.Type == "session_meta" && !_ownerMetadataSeen)
        {
            ApplyOwnerMetadata(line);
            return;
        }

        if (IsCopiedPrefix(envelope.Ordinal))
        {
            Stats.CopiedPrefixLinesSkipped++;
            return;
        }

        if (envelope.Timestamp is { } timestamp
            && (Stats.LastEventAt is null || timestamp > Stats.LastEventAt))
        {
            Stats.LastEventAt = timestamp;
        }

        switch (envelope.Type)
        {
            case "token_usage_record":
                ApplyResponse(line, lineOffset, batch);
                break;
            case "turn_context":
                ApplyTurnContext(line, envelope, batch);
                break;
            case "compacted":
                ApplyCompactionMarker("compacted", envelope, batch);
                break;
            case "event_msg":
                switch (envelope.PayloadType)
                {
                    case "token_count":
                        ApplyTokenCount(line, envelope, batch);
                        break;
                    case "thread_settings_applied":
                        ApplySettings(line, envelope);
                        break;
                    case "context_compacted":
                        ApplyCompactionMarker("context_compacted", envelope, batch);
                        break;
                }

                break;
        }
    }

    private static string? TopLevelType(ReadOnlySpan<byte> head)
    {
        try
        {
            var reader = new Utf8JsonReader(head, isFinalBlock: false, state: default);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return null;
            }

            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                var isType = reader.ValueTextEquals("type"u8);
                if (reader.ValueTextEquals("payload"u8) || !reader.Read())
                {
                    return null;
                }

                if (isType)
                {
                    return reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
                }

                if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                {
                    return null;
                }
            }
        }
        catch (JsonException)
        {
        }

        return null;
    }

    /// <summary>
    /// An oversized line skipped by the reader. Its kind is known only when
    /// the reader proved it from the record head (for example a large
    /// <c>compacted</c> history replacement).
    /// </summary>
    public void ProcessSkippedOversizedLine(string? recordType, CodexResponseLedgerBatch batch)
    {
        // A compaction history or a message body carries no usage of its own: leaving it out loses nothing.
        // Only a line that may have held a response, a model or a tier is reported as unread.
        if (recordType is not ("compacted" or "response_item")) Stats.OversizedLinesSkipped++;
        if (string.Equals(recordType, "compacted", StringComparison.Ordinal))
        {
            // Copied compaction markers only occur in the copied prefix, which
            // precedes every own response, so no own response can be pending.
            ApplyCompactionMarker("compacted", new Envelope(null, null, "compacted", null), batch);
        }
    }

    private bool IsCopiedPrefix(long? ordinal)
    {
        if (_historyStartOrdinal is not > 0)
        {
            return false;
        }

        // A sub-agent rollout numbers every record; an unnumbered record in
        // one cannot be placed after the inherited prefix and is not used.
        return ordinal is null || ordinal < _historyStartOrdinal;
    }

    private void ApplyOwnerMetadata(string line)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            if (!document.RootElement.TryGetProperty("payload", out var payload)
                || payload.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            var metadataId = ReadString(payload, "id") ?? ReadString(payload, "session_id");
            var identity = CanonicalSessionIdentity.Resolve(SourcePath, metadataId);
            if (identity.MetadataMismatch)
            {
                // Copied ancestor metadata ahead of the owner's: it must not
                // define the inherited-prefix boundary. The filename identity
                // stays the owner and a later matching session_meta is used.
                Stats.OwnerMetadataMismatch = true;
                return;
            }

            _ownerMetadataSeen = true;
            OwnerSessionId = identity.CanonicalSessionId;
            if (payload.TryGetProperty("subagent_history_start_ordinal", out var start)
                && start.ValueKind == JsonValueKind.Number
                && start.TryGetInt64(out var startValue)
                && startValue > 0)
            {
                _historyStartOrdinal = startValue;
            }

            var threadSource = ReadString(payload, "thread_source");
            string? nestedParent = null;
            var nestedSubagent = false;
            if (payload.TryGetProperty("source", out var source)
                && source.ValueKind == JsonValueKind.Object
                && source.TryGetProperty("subagent", out var subagent))
            {
                nestedSubagent = subagent.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);
                if (subagent.ValueKind == JsonValueKind.Object
                    && subagent.TryGetProperty("thread_spawn", out var spawn)
                    && spawn.ValueKind == JsonValueKind.Object)
                {
                    nestedParent = ReadString(spawn, "parent_thread_id");
                }
            }

            var forkedFrom = ReadString(payload, "forked_from_id");
            var isSubagent = nestedSubagent
                             || string.Equals(threadSource, "subagent", StringComparison.OrdinalIgnoreCase)
                             || string.Equals(threadSource, "sub_agent", StringComparison.OrdinalIgnoreCase);
            SessionKind = isSubagent ? "subagent" : forkedFrom is not null ? "fork" : "root";
            var parent = forkedFrom ?? ReadString(payload, "parent_thread_id") ?? nestedParent;
            ParentSessionId = CanonicalSessionIdentity.TryNormalize(parent, out var normalizedParent)
                ? normalizedParent
                : null;
            ModelProvider = ReadString(payload, "model_provider")?.Trim().ToLowerInvariant();
            Originator = Truncate(ReadString(payload, "originator")?.Trim(), 64);
        }
        catch (JsonException)
        {
            // Unreadable owner metadata: the filename identity stays the owner.
        }
    }

    private void ApplyResponse(string line, long lineOffset, CodexResponseLedgerBatch batch)
    {
        Stats.RecordsSeen++;
        if (!CodexEventParser.TryParseTokenUsageRecord(line, out var record, out _)
            || record is null)
        {
            Stats.RecordsInvalid++;
            return;
        }

        if (record.ThreadId is { } threadId
            && !string.Equals(threadId, OwnerSessionId, StringComparison.OrdinalIgnoreCase))
        {
            Stats.RecordsForeignThread++;
            return;
        }

        CodexTurnSettingsSnapshot? settings = _latestSettings;
        string? turnContextModel = null;
        if (record.TurnId is { } turnId)
        {
            if (!_turnSettings.TryGetValue(turnId, out settings))
            {
                settings = _latestSettings;
                _turnSettings[turnId] = settings;
            }

            _turnContextModels.TryGetValue(turnId, out turnContextModel);
        }

        if (Stats.FirstRecordAt is null || record.Timestamp < Stats.FirstRecordAt)
        {
            Stats.FirstRecordAt = record.Timestamp;
        }

        if (Stats.LastEventAt is null || record.Timestamp > Stats.LastEventAt)
        {
            Stats.LastEventAt = record.Timestamp;
        }

        var issuer = Issuer;
        batch.Responses.Add(
            new CodexResponseLedgerEntry(
                issuer,
                ContentFingerprint(OwnerSessionId, record),
                record.ResponseId,
                OwnerSessionId,
                record.SessionId,
                record.TurnId,
                record.RootTurnId,
                record.Timestamp,
                SourcePath,
                record.Ordinal,
                lineOffset,
                record.Usage,
                record.Model,
                turnContextModel,
                settings,
                SessionKind,
                ParentSessionId,
                ModelProvider,
                Originator));
        _lastRecordResponseId = record.ResponseId;
        _lastRecordIssuer = issuer;
        _pendingPairUsage = record.Usage;
        _tokenCountSinceLastRecord = false;
    }

    /// <summary>
    /// The first own token_count after a record whose last_token_usage equals
    /// the record's usage is that response's token_count (the legacy ledger
    /// keys its sample by it). A different last usage (for example after a
    /// compaction) ends the wait: that record has no token_count of its own.
    /// </summary>
    private void ApplyTokenCount(string line, Envelope envelope, CodexResponseLedgerBatch batch)
    {
        _tokenCountSinceLastRecord = true;
        if (_pendingPairUsage is not { } pending
            || _lastRecordResponseId is not { } responseId
            || envelope.Timestamp is not { } observedAt)
        {
            return;
        }

        TokenUsage? last = null;
        try
        {
            using var document = JsonDocument.Parse(line);
            if (document.RootElement.TryGetProperty("payload", out var payload)
                && payload.ValueKind == JsonValueKind.Object
                && payload.TryGetProperty("info", out var info)
                && info.ValueKind == JsonValueKind.Object
                && info.TryGetProperty("last_token_usage", out var lastElement)
                && lastElement.ValueKind == JsonValueKind.Object)
            {
                last = new TokenUsage(
                    ReadInt64(lastElement, "input_tokens"),
                    ReadInt64(lastElement, "cached_input_tokens"),
                    ReadInt64(lastElement, "cache_write_input_tokens"),
                    ReadInt64(lastElement, "output_tokens"),
                    ReadInt64(lastElement, "reasoning_output_tokens"),
                    ReadInt64(lastElement, "total_tokens"));
            }
            else if (document.RootElement.TryGetProperty("payload", out var quotaOnly)
                     && quotaOnly.ValueKind == JsonValueKind.Object
                     && quotaOnly.TryGetProperty("info", out var nullInfo)
                     && nullInfo.ValueKind == JsonValueKind.Null)
            {
                // A quota-only token_count carries no usage; keep waiting.
                return;
            }
        }
        catch (JsonException)
        {
        }

        _pendingPairUsage = null;
        if (last is null || last != pending)
        {
            return;
        }

        Stats.TokenCountsPaired++;
        batch.Pairs.Add(
            new CodexResponseTokenPair(
                _lastRecordIssuer ?? Issuer,
                responseId,
                OwnerSessionId,
                observedAt,
                envelope.Ordinal,
                SourcePath));
    }

    /// <summary>Issuer namespace of this rollout's response identifiers.</summary>
    private string Issuer => string.IsNullOrWhiteSpace(ModelProvider) ? "unknown" : ModelProvider;

    private static string ContentFingerprint(string sessionId, CodexTokenUsageRecord record)
    {
        var usage = record.Usage;
        var canonical = string.Join(
            '|',
            "codex.response.v1",
            sessionId,
            record.TurnId ?? string.Empty,
            record.Timestamp.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            usage.InputTokens.ToString(CultureInfo.InvariantCulture),
            usage.CachedInputTokens.ToString(CultureInfo.InvariantCulture),
            usage.CacheWriteInputTokens.ToString(CultureInfo.InvariantCulture),
            usage.OutputTokens.ToString(CultureInfo.InvariantCulture),
            usage.ReasoningOutputTokens.ToString(CultureInfo.InvariantCulture),
            usage.ReportedTotalTokens.ToString(CultureInfo.InvariantCulture),
            record.Model ?? string.Empty);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)))[..32];
    }

    private static long ReadInt64(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt64(out var number)
            ? number
            : 0;

    private void ApplyTurnContext(string line, Envelope envelope, CodexResponseLedgerBatch batch)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            if (!document.RootElement.TryGetProperty("payload", out var payload)
                || payload.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            var turnId = ReadString(payload, "turn_id")?.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(turnId))
            {
                return;
            }

            Stats.TurnContextsSeen++;
            var model = NormalizeModel(ReadString(payload, "model"));
            if (_turnContextModels.TryAdd(turnId, model))
            {
                batch.TurnContexts.Add(
                    new CodexResponseTurnContext(
                        turnId,
                        OwnerSessionId,
                        model,
                        Truncate(ReadString(payload, "effort")?.Trim().ToLowerInvariant(), 32),
                        envelope.Timestamp ?? DateTimeOffset.MinValue,
                        SourcePath,
                        envelope.Ordinal));
            }
        }
        catch (JsonException)
        {
        }
    }

    private void ApplySettings(string line, Envelope envelope)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            if (!document.RootElement.TryGetProperty("payload", out var payload)
                || payload.ValueKind != JsonValueKind.Object
                || !payload.TryGetProperty("thread_settings", out var settings)
                || settings.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            var threadId = ReadString(payload, "thread_id");
            if (CanonicalSessionIdentity.TryNormalize(threadId, out var normalizedThread)
                && !string.Equals(normalizedThread, OwnerSessionId, StringComparison.OrdinalIgnoreCase))
            {
                // Settings of another thread never describe this file's turns.
                return;
            }

            Stats.SettingsSeen++;
            _latestSettings = new CodexTurnSettingsSnapshot(
                NormalizeModel(ReadString(settings, "model")) ?? string.Empty,
                Truncate(ReadString(settings, "service_tier")?.Trim().ToLowerInvariant(), 32) ?? string.Empty,
                envelope.Timestamp ?? DateTimeOffset.MinValue,
                envelope.Ordinal);
        }
        catch (JsonException)
        {
        }
    }

    private void ApplyCompactionMarker(string kind, Envelope envelope, CodexResponseLedgerBatch batch)
    {
        Stats.CompactionMarkers++;
        if (_lastRecordResponseId is null || _tokenCountSinceLastRecord)
        {
            return;
        }

        batch.Compactions.Add(
            new CodexResponseCompaction(
                _lastRecordIssuer ?? Issuer,
                _lastRecordResponseId,
                OwnerSessionId,
                kind,
                envelope.Timestamp,
                SourcePath,
                envelope.Ordinal));
    }

    private static bool MightBeCandidate(string line)
    {
        foreach (var marker in CandidateMarkers)
        {
            if (line.Contains(marker, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private readonly record struct Envelope(
        DateTimeOffset? Timestamp,
        long? Ordinal,
        string? Type,
        string? PayloadType);

    /// <summary>
    /// Reads only the record envelope (timestamp, ordinal, type and the
    /// payload's own "type") without materializing the payload, so large
    /// history replacements are classified cheaply.
    /// </summary>
    private static bool TryReadEnvelope(string line, out Envelope envelope)
    {
        envelope = default;
        var probeLength = Math.Min(line.Length, EnvelopeProbeChars);
        var bytes = Encoding.UTF8.GetBytes(line.Substring(0, probeLength));
        var reader = new Utf8JsonReader(bytes, isFinalBlock: probeLength == line.Length, state: default);
        DateTimeOffset? timestamp = null;
        long? ordinal = null;
        string? type = null;
        string? payloadType = null;
        var truncated = false;
        try
        {
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return false;
            }

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                {
                    break;
                }

                if (reader.TokenType != JsonTokenType.PropertyName || reader.CurrentDepth != 1)
                {
                    return false;
                }

                if (reader.ValueTextEquals("payload"u8))
                {
                    if (!reader.Read())
                    {
                        break;
                    }

                    if (reader.TokenType == JsonTokenType.StartObject
                        && reader.Read()
                        && reader.TokenType == JsonTokenType.PropertyName
                        && reader.ValueTextEquals("type"u8)
                        && reader.Read()
                        && reader.TokenType == JsonTokenType.String)
                    {
                        payloadType = reader.GetString();
                    }

                    break;
                }

                var name = reader.GetString();
                if (!reader.Read())
                {
                    break;
                }

                switch (name)
                {
                    case "timestamp" when reader.TokenType == JsonTokenType.String:
                        if (DateTimeOffset.TryParse(
                                reader.GetString(),
                                CultureInfo.InvariantCulture,
                                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                                out var parsed))
                        {
                            timestamp = parsed;
                        }

                        break;
                    case "ordinal" when reader.TokenType == JsonTokenType.Number:
                        if (reader.TryGetInt64(out var value))
                        {
                            ordinal = value;
                        }

                        break;
                    case "type" when reader.TokenType == JsonTokenType.String:
                        type = reader.GetString();
                        break;
                    default:
                        if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray
                            && !reader.TrySkip())
                        {
                            // The probe ended inside an unexpected envelope value.
                            truncated = true;
                        }

                        break;
                }

                if (truncated)
                {
                    break;
                }
            }
        }
        catch (JsonException)
        {
            if (type is null)
            {
                return false;
            }
        }

        if (type is null)
        {
            return false;
        }

        envelope = new Envelope(timestamp, ordinal, type, payloadType);
        return true;
    }

    private static string? NormalizeModel(string? model)
    {
        var trimmed = model?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : Truncate(trimmed.ToLowerInvariant(), 128);
    }

    private static string? ReadString(JsonElement element, string name)
    {
        return element.ValueKind == JsonValueKind.Object
               && element.TryGetProperty(name, out var value)
               && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static string? Truncate(string? value, int maximum)
    {
        return value is null || value.Length <= maximum ? value : value[..maximum];
    }
}
