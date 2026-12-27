using System.Collections.ObjectModel;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using TokenScope.Core.Domain;
using TokenScope.Core.History;
using TokenScope.Core.Parsing;

namespace TokenScope.Core.Accounting;

internal sealed record AccountingCreateThreadProvenanceSource(
    int SourceManifestIndex,
    string ReplayPath,
    long SealedLength,
    string? CanonicalSessionId,
    string ContinuityFingerprint);

internal sealed record AccountingCreateThreadProvenanceScanResult(
    IReadOnlyList<HistoryIndependentRootProof> Proofs,
    IReadOnlyDictionary<string, HistoryIndependentRootProof> ProofsBySessionId,
    int CandidateChildCount,
    int RejectedCandidateCount,
    int ConflictCount);

internal static partial class AccountingCreateThreadProvenanceScanner
{
    private const int MaxRelevantLineChars = 16 * 1024 * 1024;
    private const string DirectKind = "codex_app_create_thread";
    private const string NestedKind =
        "exec_nested_codex_app_create_thread";
    private const string NestedCreateMethod =
        "tools.codex_app__create_thread";
    private static readonly TimeSpan MaximumCreationLead =
        TimeSpan.FromMinutes(5);
    private static readonly string[] DirectArgumentKeys =
    [
        "model",
        "prompt",
        "target",
        "thinking"
    ];

    [GeneratedRegex(
        """\A\s*const\s+prompt\s*=\s*`(?:\\.|[^`\\])*`\s*;\s*const\s+result\s*=\s*await\s+tools\.codex_app__create_thread\s*\(\s*\{\s*prompt\s*,\s*target\s*:\s*\{\s*type\s*:\s*"(?:\\.|[^"\\])*"\s*,\s*projectId\s*:\s*"(?:\\.|[^"\\])*"\s*,\s*environment\s*:\s*\{\s*type\s*:\s*"(?:\\.|[^"\\])*"\s*\}\s*\}\s*\}\s*\)\s*;\s*text\s*\(\s*result\s*\)\s*;?\s*\z""",
        RegexOptions.CultureInvariant | RegexOptions.Singleline,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex NestedCreateInvocationRegex();

    public static async Task<AccountingCreateThreadProvenanceScanResult>
        ScanAsync(
            IReadOnlyList<AccountingCreateThreadProvenanceSource> sources,
            CancellationToken cancellationToken = default)
    {
        var observations = new List<SourceObservation>(sources.Count);
        var bySessionId = new Dictionary<string, SourceObservation>(
            StringComparer.OrdinalIgnoreCase);
        var sourceIdentityConflict = false;
        var parser = new CodexEventParser();

        foreach (var source in sources.OrderBy(
                     static source => source.SourceManifestIndex))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var observation = await ScanSourceAsync(
                source,
                parser,
                cancellationToken);
            observations.Add(observation);
            if (TryNormalizeSessionId(
                    source.CanonicalSessionId,
                    out var canonicalSessionId)
                && !bySessionId.TryAdd(
                    canonicalSessionId,
                    observation))
            {
                sourceIdentityConflict = true;
            }

            observation.DiscardUnneededTokenFingerprints();
        }

        var candidatesByChild =
            new Dictionary<string, List<CreationCandidate>>(
                StringComparer.OrdinalIgnoreCase);
        var callOutputConflicts = 0;
        var callsById = observations
            .SelectMany(
                static parent => parent.CreationCalls.Select(
                    call => (Parent: parent, Call: call)))
            .GroupBy(
                static observation => observation.Call.CallId,
                StringComparer.Ordinal)
            .ToDictionary(
                static group => group.Key,
                static group => group.ToArray(),
                StringComparer.Ordinal);
        var outputsById = observations
            .SelectMany(
                static parent => parent.CreationOutputs.Select(
                    output => (Parent: parent, Output: output)))
            .GroupBy(
                static observation => observation.Output.CallId,
                StringComparer.Ordinal);
        foreach (var outputGroup in outputsById)
        {
            if (!callsById.TryGetValue(
                    outputGroup.Key,
                    out var matchingCalls)
                || matchingCalls.Length != 1
                || outputGroup.Count() != 1)
            {
                callOutputConflicts++;
                continue;
            }

            var matchingCall = matchingCalls[0];
            var matchingOutput = outputGroup.Single();
            if (!ReferenceEquals(
                    matchingCall.Parent,
                    matchingOutput.Parent)
                || !string.Equals(
                    matchingCall.Call.Kind,
                    matchingOutput.Output.Kind,
                    StringComparison.Ordinal))
            {
                callOutputConflicts++;
                continue;
            }

            var candidate = new CreationCandidate(
                matchingCall.Parent,
                matchingCall.Call,
                matchingOutput.Output);
            if (!candidatesByChild.TryGetValue(
                    matchingOutput.Output.ChildSessionId,
                    out var candidates))
            {
                candidates = [];
                candidatesByChild.Add(
                    matchingOutput.Output.ChildSessionId,
                    candidates);
            }

            candidates.Add(candidate);
        }

        var proofs = new List<HistoryIndependentRootProof>();
        var rejected = 0;
        var conflicts = callOutputConflicts
                        + (sourceIdentityConflict ? 1 : 0);
        foreach (var (childSessionId, candidates) in candidatesByChild)
        {
            if (sourceIdentityConflict
                || candidates.Count != 1
                || !bySessionId.TryGetValue(
                    childSessionId,
                    out var child))
            {
                rejected++;
                if (candidates.Count != 1)
                {
                    conflicts++;
                }

                continue;
            }

            var candidate = candidates[0];
            if (!TryBuildProof(
                    candidate,
                    child,
                    out var proof))
            {
                rejected++;
                continue;
            }

            proofs.Add(proof);
        }

        var ordered = proofs
            .OrderBy(
                static proof => proof.ChildSessionId,
                StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var proofMap =
            new Dictionary<string, HistoryIndependentRootProof>(
                StringComparer.OrdinalIgnoreCase);
        foreach (var proof in ordered)
        {
            if (!proofMap.TryAdd(proof.ChildSessionId, proof))
            {
                conflicts++;
                rejected++;
            }
        }

        if (proofMap.Count != ordered.Length)
        {
            ordered = proofMap.Values
                .OrderBy(
                    static proof => proof.ChildSessionId,
                    StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        if (conflicts != 0
            && proofMap.Count != 0)
        {
            rejected += proofMap.Count;
            proofMap.Clear();
            ordered = [];
        }

        return new AccountingCreateThreadProvenanceScanResult(
            ordered,
            new ReadOnlyDictionary<string, HistoryIndependentRootProof>(
                proofMap),
            candidatesByChild.Count,
            rejected,
            conflicts);
    }

    private static async Task<SourceObservation> ScanSourceAsync(
        AccountingCreateThreadProvenanceSource source,
        CodexEventParser parser,
        CancellationToken cancellationToken)
    {
        var before = new FileInfo(source.ReplayPath);
        before.Refresh();
        if (!before.Exists || before.Length != source.SealedLength)
        {
            throw new InvalidDataException(
                "A replay source changed before create-thread provenance scanning.");
        }

        var observation = new SourceObservation(source);
        await using (var stream = new FileStream(
                         source.ReplayPath,
                         FileMode.Open,
                         FileAccess.Read,
                         FileShare.Read,
                         bufferSize: 1024 * 1024,
                         FileOptions.Asynchronous
                         | FileOptions.SequentialScan))
        using (var reader = new StreamReader(
                   stream,
                   new UTF8Encoding(
                       encoderShouldEmitUTF8Identifier: false,
                       throwOnInvalidBytes: true),
                   detectEncodingFromByteOrderMarks: true,
                   bufferSize: 1024 * 1024,
                   leaveOpen: false))
        {
            long lineNumber = 0;
            while (await reader.ReadLineAsync(cancellationToken)
                   is { } line)
            {
                cancellationToken.ThrowIfCancellationRequested();
                lineNumber++;
                if (!MightContainProofEvidence(line))
                {
                    continue;
                }

                if (line.Length > MaxRelevantLineChars)
                {
                    observation.StructuralFailure = true;
                    continue;
                }

                try
                {
                    using var document = JsonDocument.Parse(line);
                    InspectLine(
                        observation,
                        parser,
                        line,
                        lineNumber,
                        document.RootElement);
                }
                catch (Exception exception) when (
                    exception is JsonException
                        or FormatException
                        or DecoderFallbackException)
                {
                    observation.StructuralFailure = true;
                }
            }
        }

        var after = new FileInfo(source.ReplayPath);
        after.Refresh();
        if (!after.Exists || after.Length != source.SealedLength)
        {
            throw new InvalidDataException(
                "A replay source changed during create-thread provenance scanning.");
        }

        return observation;
    }

    private static bool MightContainProofEvidence(string line)
    {
        return line.Contains(
                   "\"session_meta\"",
                   StringComparison.Ordinal)
               || line.Contains(
                   "\"token_count\"",
                   StringComparison.Ordinal)
               || line.Contains(
                   "\"function_call\"",
                   StringComparison.Ordinal)
               || line.Contains(
                   "\"function_call_output\"",
                   StringComparison.Ordinal)
               || line.Contains(
                   "\"custom_tool_call\"",
                   StringComparison.Ordinal)
               || line.Contains(
                   "\"custom_tool_call_output\"",
                   StringComparison.Ordinal)
               || line.Contains(
                   "\"user_message\"",
                   StringComparison.Ordinal);
    }

    private static void InspectLine(
        SourceObservation observation,
        CodexEventParser parser,
        string line,
        long lineNumber,
        JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !TryGetString(root, "type", out var outerType)
            || !root.TryGetProperty("payload", out var payload)
            || payload.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        var observedAt = TryReadTimestamp(root);
        if (string.Equals(
                outerType,
                "session_meta",
                StringComparison.Ordinal))
        {
            observation.ObserveSessionMeta(payload, observedAt);
            return;
        }

        if (string.Equals(
                outerType,
                "event_msg",
                StringComparison.Ordinal)
            && TryGetString(payload, "type", out var eventType))
        {
            if (string.Equals(
                    eventType,
                    "user_message",
                    StringComparison.Ordinal)
                && observation.FirstUserMessage is null
                && TryGetString(
                    payload,
                    "message",
                    out var userMessage))
            {
                observation.FirstUserMessage = userMessage;
                return;
            }

            if (string.Equals(
                    eventType,
                    "token_count",
                    StringComparison.Ordinal))
            {
                if (payload.TryGetProperty(
                        "info",
                        out var info)
                    && info.ValueKind == JsonValueKind.Null)
                {
                    return;
                }

                observation.ObserveTokenLine(
                    parser,
                    line);
                return;
            }
        }

        if (!string.Equals(
                outerType,
                "response_item",
                StringComparison.Ordinal)
            || !TryGetString(
                payload,
                "type",
                out var responseType))
        {
            return;
        }

        if (string.Equals(
                responseType,
                "function_call",
                StringComparison.Ordinal))
        {
            ObserveDirectCall(
                observation,
                payload,
                lineNumber,
                observedAt);
        }
        else if (string.Equals(
                     responseType,
                     "custom_tool_call",
                     StringComparison.Ordinal))
        {
            ObserveNestedCall(
                observation,
                payload,
                lineNumber,
                observedAt);
        }
        else if (string.Equals(
                     responseType,
                     "function_call_output",
                     StringComparison.Ordinal))
        {
            ObserveDirectOutput(
                observation,
                payload,
                lineNumber,
                observedAt);
        }
        else if (string.Equals(
                     responseType,
                     "custom_tool_call_output",
                     StringComparison.Ordinal))
        {
            ObserveNestedOutput(
                observation,
                payload,
                lineNumber,
                observedAt);
        }
    }

    private static void ObserveDirectCall(
        SourceObservation observation,
        JsonElement payload,
        long lineNumber,
        DateTimeOffset? observedAt)
    {
        if (observedAt is null
            || !TryGetString(payload, "name", out var name)
            || !string.Equals(
                name,
                "create_thread",
                StringComparison.Ordinal)
            || !TryGetString(
                payload,
                "namespace",
                out var toolNamespace)
            || !string.Equals(
                toolNamespace,
                "codex_app",
                StringComparison.Ordinal)
            || !TryGetString(
                payload,
                "call_id",
                out var callId)
            || !TryGetString(
                payload,
                "arguments",
                out var arguments)
            || !TryReadDirectPrompt(
                arguments,
                out var prompt))
        {
            return;
        }

        observation.CreationCalls.Add(
            new CreationCall(
                DirectKind,
                callId,
                lineNumber,
                observedAt.Value,
                prompt));
    }

    private static void ObserveNestedCall(
        SourceObservation observation,
        JsonElement payload,
        long lineNumber,
        DateTimeOffset? observedAt)
    {
        if (observedAt is null
            || !TryGetString(payload, "name", out var name)
            || !string.Equals(name, "exec", StringComparison.Ordinal)
            || !TryGetString(
                payload,
                "call_id",
                out var callId)
            || !TryGetString(payload, "input", out var input)
            || !IsStrictNestedCreateInvocation(input))
        {
            return;
        }

        observation.CreationCalls.Add(
            new CreationCall(
                NestedKind,
                callId,
                lineNumber,
                observedAt.Value,
                Prompt: null));
    }

    private static void ObserveDirectOutput(
        SourceObservation observation,
        JsonElement payload,
        long lineNumber,
        DateTimeOffset? observedAt)
    {
        if (observedAt is null
            || !TryGetString(
                payload,
                "call_id",
                out var callId)
            || !TryGetString(payload, "output", out var output)
            || !TryReadDirectThreadId(
                output,
                out var childSessionId))
        {
            return;
        }

        observation.CreationOutputs.Add(
            new CreationOutput(
                DirectKind,
                callId,
                lineNumber,
                observedAt.Value,
                childSessionId));
    }

    private static void ObserveNestedOutput(
        SourceObservation observation,
        JsonElement payload,
        long lineNumber,
        DateTimeOffset? observedAt)
    {
        if (observedAt is null
            || !TryGetString(
                payload,
                "call_id",
                out var callId)
            || !payload.TryGetProperty(
                "output",
                out var output)
            || !TryReadNestedThreadId(
                output,
                out var childSessionId))
        {
            return;
        }

        observation.CreationOutputs.Add(
            new CreationOutput(
                NestedKind,
                callId,
                lineNumber,
                observedAt.Value,
                childSessionId));
    }

    private static bool TryBuildProof(
        CreationCandidate candidate,
        SourceObservation child,
        out HistoryIndependentRootProof proof)
    {
        proof = null!;
        var parent = candidate.Parent;
        var call = candidate.Call;
        var output = candidate.Output;
        if (parent.StructuralFailure
            || child.StructuralFailure
            || parent.TokenParseInvalid
            || child.TokenParseInvalid
            || !parent.HasTrustedCanonicalMetadata(
                requiredThreadSource: "user")
            || !string.Equals(
                parent.HistoryMode,
                "legacy",
                StringComparison.Ordinal)
            || !string.Equals(
                parent.SourceScalar,
                "vscode",
                StringComparison.Ordinal)
            || !string.Equals(
                parent.Originator,
                "Codex Desktop",
                StringComparison.Ordinal)
            || !child.HasTrustedCanonicalMetadata(
                requiredThreadSource: "subagent")
            || child.HasExplicitAncestry
            || child.HasForeignSessionMetadata
            || !string.Equals(
                child.HistoryMode,
                "legacy",
                StringComparison.Ordinal)
            || !string.Equals(
                child.SourceScalar,
                "vscode",
                StringComparison.Ordinal)
            || !string.Equals(
                child.Originator,
                "Codex Desktop",
                StringComparison.Ordinal)
            || string.Equals(
                parent.CanonicalSessionId,
                child.CanonicalSessionId,
                StringComparison.OrdinalIgnoreCase)
            || !string.Equals(
                parent.Cwd,
                child.Cwd,
                StringComparison.OrdinalIgnoreCase)
            || parent.StartedAt is null
            || child.StartedAt is null
            || parent.StartedAt.Value > call.ObservedAt
            || call.LineNumber >= output.LineNumber
            || call.ObservedAt > output.ObservedAt
            || output.ObservedAt > child.StartedAt.Value
            || child.StartedAt.Value - output.ObservedAt
            > MaximumCreationLead
            || child.TokenFingerprints.Count == 0
            || parent.TokenFingerprints.Count == 0)
        {
            return false;
        }

        var first = child.TokenFingerprints[0];
        var firstTotalEqualsLast =
            first.Last is not null
            && first.Total == first.Last;
        var firstTotalPositive =
            IsNonNegative(first.Total)
            && first.Total.ReportedTotalTokens > 0;
        var sequenceMonotonic = true;
        for (var index = 1;
             index < child.TokenFingerprints.Count;
             index++)
        {
            if (!child.TokenFingerprints[index].Total.IsMonotonicFrom(
                    child.TokenFingerprints[index - 1].Total))
            {
                sequenceMonotonic = false;
                break;
            }
        }

        var parentFingerprints =
            parent.TokenFingerprints.ToHashSet();
        var parentFingerprintOverlapAbsent =
            child.TokenFingerprints.All(
                fingerprint => !parentFingerprints.Contains(
                    fingerprint));
        var direct = string.Equals(
            call.Kind,
            DirectKind,
            StringComparison.Ordinal);
        var promptEnvelopeVerified =
            direct
            && call.Prompt is not null
            && child.FirstUserMessage is not null
            && ContainsEscapedPrompt(
                child.FirstUserMessage,
                call.Prompt);
        if (!firstTotalEqualsLast
            || !firstTotalPositive
            || !sequenceMonotonic
            || !parentFingerprintOverlapAbsent
            || direct && !promptEnvelopeVerified)
        {
            return false;
        }

        proof = new HistoryIndependentRootProof(
            ChildSessionId: child.CanonicalSessionId,
            ParentSessionId: parent.CanonicalSessionId,
            ChildSourcePath: child.Source.ReplayPath,
            ParentSourcePath: parent.Source.ReplayPath,
            ChildSourceManifestIndex:
                child.Source.SourceManifestIndex,
            ParentSourceManifestIndex:
                parent.Source.SourceManifestIndex,
            ChildSealedLength: child.Source.SealedLength,
            ParentSealedLength: parent.Source.SealedLength,
            ChildContinuityFingerprint:
                child.Source.ContinuityFingerprint,
            ParentContinuityFingerprint:
                parent.Source.ContinuityFingerprint,
            CreationKind: call.Kind,
            CreationCallIdSha256: Sha256(call.CallId),
            CreationCallLine: call.LineNumber,
            CreationOutputLine: output.LineNumber,
            CreationCallAt: call.ObservedAt,
            CreationOutputAt: output.ObservedAt,
            ChildStartedAt: child.StartedAt.Value,
            PromptSha256: call.Prompt is null
                ? null
                : Sha256(call.Prompt),
            TaskPayloadSha256:
                child.FirstUserMessage is null
                    ? null
                    : Sha256(child.FirstUserMessage),
            PromptEnvelopeVerified: promptEnvelopeVerified,
            ForkPrefixBoundary: 0,
            ThreadIdExactMatch: true,
            NoExplicitAncestry: true,
            FirstTotalEqualsLast: true,
            FirstTotalPositive: true,
            SequenceMonotonic: true,
            ParentFingerprintOverlapAbsent: true,
            SealedSourcesVerified: false);
        return true;
    }

    private static bool TryReadDirectPrompt(
        string arguments,
        out string prompt)
    {
        prompt = string.Empty;
        try
        {
            using var document = JsonDocument.Parse(arguments);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            var keys = root.EnumerateObject()
                .Select(static property => property.Name)
                .OrderBy(
                    static key => key,
                    StringComparer.Ordinal)
                .ToArray();
            if (!keys.SequenceEqual(
                    DirectArgumentKeys,
                    StringComparer.Ordinal)
                || !TryGetString(root, "prompt", out prompt)
                || string.IsNullOrWhiteSpace(prompt))
            {
                prompt = string.Empty;
                return false;
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryReadDirectThreadId(
        string output,
        out string childSessionId)
    {
        childSessionId = string.Empty;
        try
        {
            using var document = JsonDocument.Parse(output);
            var root = document.RootElement;
            return HasExactCreateResultShape(root)
                   && TryGetString(root, "hostId", out var hostId)
                   && !string.IsNullOrWhiteSpace(hostId)
                   && TryGetString(
                       root,
                       "threadId",
                       out var threadId)
                   && TryNormalizeSessionId(
                       threadId,
                       out childSessionId);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryReadNestedThreadId(
        JsonElement output,
        out string childSessionId)
    {
        childSessionId = string.Empty;
        if (output.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        var matches = new List<string>();
        foreach (var item in output.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object
                || !TryGetString(item, "type", out var itemType)
                || !string.Equals(
                    itemType,
                    "input_text",
                    StringComparison.Ordinal)
                || !TryGetString(item, "text", out var text))
            {
                continue;
            }

            try
            {
                using var inner = JsonDocument.Parse(text);
                if (HasExactCreateResultShape(
                        inner.RootElement)
                    && TryGetString(
                        inner.RootElement,
                        "hostId",
                        out var hostId)
                    && !string.IsNullOrWhiteSpace(hostId)
                    && TryGetString(
                        inner.RootElement,
                        "threadId",
                        out var threadId)
                    && TryNormalizeSessionId(
                        threadId,
                        out var normalized))
                {
                    matches.Add(normalized);
                }
            }
            catch (JsonException)
            {
                // Status text is expected beside the single JSON result.
            }
        }

        if (matches.Count != 1)
        {
            return false;
        }

        childSessionId = matches[0];
        return true;
    }

    private static bool HasExactCreateResultShape(
        JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var keys = element.EnumerateObject()
            .Select(static property => property.Name)
            .OrderBy(
                static key => key,
                StringComparer.Ordinal)
            .ToArray();
        return keys.SequenceEqual(
            new[] { "hostId", "threadId" },
            StringComparer.Ordinal);
    }

    private static bool ContainsEscapedPrompt(
        string childTask,
        string parentPrompt)
    {
        var normalizedChild = NormalizeWhitespace(childTask);
        var normalizedPrompt = NormalizeWhitespace(
            parentPrompt.Replace(
                ">",
                "&gt;",
                StringComparison.Ordinal));
        return normalizedPrompt.Length > 0
               && normalizedChild.Contains(
                   normalizedPrompt,
                   StringComparison.Ordinal);
    }

    private static string NormalizeWhitespace(string value)
    {
        var builder = new StringBuilder(value.Length);
        var pendingSpace = false;
        foreach (var character in value.Normalize())
        {
            if (char.IsWhiteSpace(character))
            {
                pendingSpace = builder.Length > 0;
                continue;
            }

            if (pendingSpace)
            {
                builder.Append(' ');
                pendingSpace = false;
            }

            builder.Append(character);
        }

        return builder.ToString().Trim();
    }

    private static bool IsStrictNestedCreateInvocation(
        string value)
    {
        if (CountOccurrences(
                value,
                NestedCreateMethod) != 1
            || CountOccurrences(value, "tools.") != 1
            || value.Contains("${", StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            return NestedCreateInvocationRegex().IsMatch(value);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    private static int CountOccurrences(
        string value,
        string sought)
    {
        var count = 0;
        var offset = 0;
        while ((offset = value.IndexOf(
                    sought,
                    offset,
                    StringComparison.Ordinal)) >= 0)
        {
            count++;
            offset += sought.Length;
        }

        return count;
    }

    private static DateTimeOffset? TryReadTimestamp(
        JsonElement root)
    {
        return TryGetString(root, "timestamp", out var value)
               && DateTimeOffset.TryParse(
                   value,
                   CultureInfo.InvariantCulture,
                   DateTimeStyles.AssumeUniversal
                   | DateTimeStyles.AdjustToUniversal,
                   out var parsed)
            ? parsed
            : null;
    }

    private static bool TryGetString(
        JsonElement element,
        string propertyName,
        out string value)
    {
        value = string.Empty;
        return element.TryGetProperty(
                   propertyName,
                   out var property)
               && property.ValueKind == JsonValueKind.String
               && property.GetString() is { } text
               && (value = text) is not null;
    }

    private static bool TryNormalizeSessionId(
        string? value,
        out string normalized)
    {
        if (Guid.TryParse(value, out var parsed))
        {
            normalized = parsed.ToString("D");
            return true;
        }

        normalized = string.Empty;
        return false;
    }

    private static bool IsNonNegative(TokenUsage usage)
    {
        return usage.InputTokens >= 0
               && usage.CachedInputTokens >= 0
               && usage.CacheWriteInputTokens >= 0
               && usage.OutputTokens >= 0
               && usage.ReasoningOutputTokens >= 0
               && usage.ReportedTotalTokens >= 0;
    }

    private static string Sha256(string value)
    {
        return Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(value)))
            .ToLowerInvariant();
    }

    private sealed class SourceObservation
    {
        private bool _hasCanonicalMetadata;

        public SourceObservation(
            AccountingCreateThreadProvenanceSource source)
        {
            Source = source;
            CanonicalSessionId =
                TryNormalizeSessionId(
                    source.CanonicalSessionId,
                    out var normalized)
                    ? normalized
                    : string.Empty;
        }

        public AccountingCreateThreadProvenanceSource Source { get; }

        public string CanonicalSessionId { get; }

        public string? Cwd { get; private set; }

        public string? Originator { get; private set; }

        public string? ThreadSource { get; private set; }

        public string? HistoryMode { get; private set; }

        public string? SourceScalar { get; private set; }

        public DateTimeOffset? StartedAt { get; private set; }

        public bool MetadataConflict { get; private set; }

        public bool HasForeignSessionMetadata { get; private set; }

        public bool HasExplicitAncestry { get; private set; }

        public bool StructuralFailure { get; set; }

        public bool TokenParseInvalid { get; private set; }

        public string? FirstUserMessage { get; set; }

        public List<TokenFingerprint> TokenFingerprints { get; } =
            [];

        public List<CreationCall> CreationCalls { get; } = [];

        public List<CreationOutput> CreationOutputs { get; } = [];

        public void ObserveSessionMeta(
            JsonElement payload,
            DateTimeOffset? observedAt)
        {
            var hasId = payload.TryGetProperty("id", out _);
            var hasSessionId = payload.TryGetProperty(
                "session_id",
                out _);
            var normalizedId = string.Empty;
            var normalizedSessionId = string.Empty;
            var idValid = TryGetString(payload, "id", out var id)
                          && TryNormalizeSessionId(
                              id,
                              out normalizedId);
            var sessionIdValid = TryGetString(
                                     payload,
                                     "session_id",
                                     out var sessionId)
                                 && TryNormalizeSessionId(
                                     sessionId,
                                     out normalizedSessionId);
            if (!hasId && !hasSessionId
                || hasId && !idValid
                || hasSessionId && !sessionIdValid
                || idValid
                   && sessionIdValid
                   && !string.Equals(
                       normalizedId,
                       normalizedSessionId,
                       StringComparison.OrdinalIgnoreCase))
            {
                HasForeignSessionMetadata = true;
                return;
            }

            var normalized = idValid
                ? normalizedId
                : normalizedSessionId;
            if (!string.Equals(
                    normalized,
                    CanonicalSessionId,
                    StringComparison.OrdinalIgnoreCase))
            {
                HasForeignSessionMetadata = true;
                return;
            }

            var cwd = TryGetString(payload, "cwd", out var cwdValue)
                ? cwdValue
                : null;
            var originator = TryGetString(
                    payload,
                    "originator",
                    out var originatorValue)
                ? originatorValue
                : null;
            var threadSource = TryGetString(
                    payload,
                    "thread_source",
                    out var threadSourceValue)
                ? threadSourceValue
                : null;
            var historyMode = TryGetString(
                    payload,
                    "history_mode",
                    out var historyModeValue)
                ? historyModeValue
                : null;
            var sourceScalar =
                payload.TryGetProperty(
                    "source",
                    out var source)
                && source.ValueKind == JsonValueKind.String
                    ? source.GetString()
                    : null;
            if (_hasCanonicalMetadata
                && (!string.Equals(
                        Cwd,
                        cwd,
                        StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(
                        Originator,
                        originator,
                        StringComparison.Ordinal)
                    || !string.Equals(
                        ThreadSource,
                        threadSource,
                        StringComparison.Ordinal)
                    || !string.Equals(
                        HistoryMode,
                        historyMode,
                        StringComparison.Ordinal)
                    || !string.Equals(
                        SourceScalar,
                        sourceScalar,
                        StringComparison.Ordinal)))
            {
                MetadataConflict = true;
            }

            _hasCanonicalMetadata = true;
            Cwd ??= cwd;
            Originator ??= originator;
            ThreadSource ??= threadSource;
            HistoryMode ??= historyMode;
            SourceScalar ??= sourceScalar;
            if (observedAt is not null
                && (StartedAt is null
                    || observedAt < StartedAt))
            {
                StartedAt = observedAt;
            }

            HasExplicitAncestry |=
                payload.TryGetProperty(
                    "parent_thread_id",
                    out _)
                || payload.TryGetProperty(
                    "forked_from_id",
                    out _)
                || payload.TryGetProperty(
                    "agent_depth",
                    out _)
                || payload.TryGetProperty(
                    "agent_path",
                    out _)
                || payload.TryGetProperty(
                    "agent_role",
                    out _)
                || payload.TryGetProperty(
                    "agent_nickname",
                    out _)
                || HasNestedParentDeclaration(payload);
        }

        public void ObserveTokenLine(
            CodexEventParser parser,
            string line)
        {
            try
            {
                var parsed = parser.Parse(
                    Source.ReplayPath,
                    line,
                    includeContent: false);
                if (parsed?.Kind != "token_count"
                    || parsed.TotalTokenUsage is null
                    || !IsNonNegative(
                        parsed.TotalTokenUsage)
                    || parsed.LastTokenUsage is not null
                       && !IsNonNegative(
                           parsed.LastTokenUsage))
                {
                    TokenParseInvalid = true;
                    return;
                }

                TokenFingerprints.Add(
                    new TokenFingerprint(
                        parsed.TotalTokenUsage,
                        parsed.LastTokenUsage,
                        parsed.ContextWindow));
            }
            catch (Exception exception) when (
                exception is JsonException
                    or FormatException)
            {
                TokenParseInvalid = true;
            }
        }

        public bool HasTrustedCanonicalMetadata(
            string requiredThreadSource)
        {
            return _hasCanonicalMetadata
                   && !MetadataConflict
                   && !HasForeignSessionMetadata
                   && !string.IsNullOrWhiteSpace(
                       CanonicalSessionId)
                   && !string.IsNullOrWhiteSpace(Cwd)
                   && string.Equals(
                       ThreadSource,
                       requiredThreadSource,
                       StringComparison.Ordinal);
        }

        public void DiscardUnneededTokenFingerprints()
        {
            var potentialChild =
                _hasCanonicalMetadata
                && string.Equals(
                    ThreadSource,
                    "subagent",
                    StringComparison.Ordinal)
                && !HasExplicitAncestry
                && string.Equals(
                    SourceScalar,
                    "vscode",
                    StringComparison.Ordinal);
            if (!potentialChild
                && CreationCalls.Count == 0
                && CreationOutputs.Count == 0)
            {
                TokenFingerprints.Clear();
            }
        }

        private static bool HasNestedParentDeclaration(
            JsonElement payload)
        {
            if (!payload.TryGetProperty(
                    "source",
                    out var source)
                || source.ValueKind != JsonValueKind.Object
                || !source.TryGetProperty(
                    "subagent",
                    out var subagent))
            {
                return false;
            }

            if (subagent.ValueKind != JsonValueKind.Object
                || !subagent.TryGetProperty(
                    "thread_spawn",
                    out var threadSpawn))
            {
                return true;
            }

            return threadSpawn.ValueKind != JsonValueKind.Object
                   || threadSpawn.TryGetProperty(
                       "parent_thread_id",
                       out _);
        }
    }

    private sealed record CreationCall(
        string Kind,
        string CallId,
        long LineNumber,
        DateTimeOffset ObservedAt,
        string? Prompt);

    private sealed record CreationOutput(
        string Kind,
        string CallId,
        long LineNumber,
        DateTimeOffset ObservedAt,
        string ChildSessionId);

    private sealed record CreationCandidate(
        SourceObservation Parent,
        CreationCall Call,
        CreationOutput Output);

    private sealed record TokenFingerprint(
        TokenUsage Total,
        TokenUsage? Last,
        long? ContextWindow);

}
