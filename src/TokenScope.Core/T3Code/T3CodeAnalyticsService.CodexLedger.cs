namespace TokenScope.Core.T3Code;

/// <summary>
/// WS-E (C-40, D-11): Codex turns of the T3 view are mapped to the native
/// per-response ledger by (native thread, native turn). That evidence
/// completes the model of Codex turns T3 recorded without one, and gives the
/// T3↔Codex overlap over the same window and scope. The ledger is built by the
/// shared rollout reader, so paginated and compressed rollouts are covered.
/// </summary>
public sealed partial class T3CodeAnalyticsService
{
    private ICodexTurnLedger? _codexLedger;

    public void AttachCodexLedger(ICodexTurnLedger ledger) => _codexLedger = ledger;

    private sealed record CodexLedgerMapping(
        IReadOnlyDictionary<(string ThreadId, string TurnId), CodexTurnLedgerTotals> ByTurn,
        bool Available,
        string? Error);

    private async Task<(Turn[] Turns, CodexLedgerMapping Mapping)> ApplyCodexLedgerAsync(
        Turn[] turns, DateTimeOffset? since, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (_codexLedger is null)
        {
            return (turns, new CodexLedgerMapping(
                new Dictionary<(string, string), CodexTurnLedgerTotals>(), false, null));
        }

        IReadOnlyDictionary<(string ThreadId, string TurnId), CodexTurnLedgerTotals> byTurn;
        try
        {
            // One bounded native snapshot: neither a later response nor the
            // preceding day's part of a split turn can enter the intersection.
            var rows = await _codexLedger.GetTurnsInWindowAsync(since, now, cancellationToken);
            byTurn = rows.ToDictionary(row => (Normalize(row.ThreadId), Normalize(row.TurnId)));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return (turns, new CodexLedgerMapping(
                new Dictionary<(string, string), CodexTurnLedgerTotals>(), false, exception.GetType().Name));
        }

        var completed = turns.Select(turn =>
        {
            if (turn.Provider != "codex" || turn.ObservedModels.Count > 0
                || turn.NativeSessionId is null || turn.NativeTurnId is null
                || !byTurn.TryGetValue((Normalize(turn.NativeSessionId), Normalize(turn.NativeTurnId)), out var native)
                || native.Models.Count == 0)
            {
                return turn;
            }

            return turn with
            {
                ObservedModels = native.Models,
                NativeModelRecovered = true,
                NativeEvidenceSource = turn.NativeEvidenceSource ?? "codex_native_response_ledger",
                ModelEvidenceSources = ["codex_native_response_model"]
            };
        }).ToArray();
        return (completed, new CodexLedgerMapping(byTurn, true, null));
    }

    private async Task<T3CodeOverview> WithCodexOverlapAsync(
        T3CodeOverview overview,
        Turn[] turns,
        CodexLedgerMapping mapping,
        bool sourcesComplete,
        CancellationToken cancellationToken)
    {
        object codexTokens;
        var coverage = overview.Coverage;
        if (!sourcesComplete)
        {
            codexTokens = new T3CodeUnavailable("observations_missing", "T3 本地来源未读全，无法核对两侧的重叠量。");
        }
        else if (_codexLedger is null || !mapping.Available)
        {
            codexTokens = new T3CodeUnavailable(
                "observations_missing",
                mapping.Error is null
                    ? "未接入 Codex 逐响应主账，无法逐条核对 T3 与 Codex 的重叠量。"
                    : "读取 Codex 逐响应主账失败（" + mapping.Error + "），本次无法核对重叠量。");
        }
        else
        {
            codexTokens = MeasureCodexOverlap(turns, mapping.ByTurn);
        }

        if (_codexLedger is not null)
        {
            try
            {
                var sourceCoverage = await _codexLedger.GetCoverageAsync(cancellationToken);
                coverage = coverage with
                {
                    UnreadFiles = sourceCoverage.UnreadFiles,
                    Sources = sourceCoverage.Sources
                };
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                coverage = coverage with
                {
                    UnreadFiles = new(null, null),
                    Sources = [new("codex_jsonl", "unreadable", "无法读取逐响应主账的覆盖状态（" + exception.GetType().Name + "）。")]
                };
            }
        }

        return overview with
        {
            Coverage = coverage,
            Overlap = new T3CodeOverlap(overview.StartsAt, overview.EndsAt, overview.TimeZone, overview.UsageScope, codexTokens)
        };
    }

    private static T3CodeOverlapTokens MeasureCodexOverlap(
        IEnumerable<Turn> projection,
        IReadOnlyDictionary<(string ThreadId, string TurnId), CodexTurnLedgerTotals> ledger)
    {
        long confirmed = 0, t3Only = 0, nativeOnly = 0, subagentOnly = 0, compactionOnly = 0;
        long missingNative = 0, mismatchNative = 0, mismatchT3 = 0;
        long confirmedResponses = 0, mismatchResponses = 0, missingResponses = 0;
        long nativeOnlyResponses = 0, subagentOnlyResponses = 0, unkeyedResponses = 0;
        long? missingT3 = null;
        var unmatchedWithoutKey = 0;
        int missing = 0, mismatched = 0, aboveThreshold = 0, unmatched = 0, unmatchedWithoutUsage = 0;
        var matched = new HashSet<(string, string)>();
        foreach (var turn in projection.Where(static turn => turn.Provider == "codex"))
        {
            var usage = turn.Usage;
            var total = usage.Input + usage.Output;
            if (turn.NativeSessionId is null || turn.NativeTurnId is null
                || !ledger.TryGetValue((Normalize(turn.NativeSessionId), Normalize(turn.NativeTurnId)), out var native)
                || native.Responses == 0)
            {
                unmatched++;
                if (turn.NativeSessionId is null || turn.NativeTurnId is null) unmatchedWithoutKey++;
                if (total.HasValue) t3Only += total.Value;
                else unmatchedWithoutUsage++;
                continue;
            }

            var key = (Normalize(native.ThreadId), Normalize(native.TurnId));
            if (!matched.Add(key)) continue;
            // T3 can label a projection "partial" even when every counter
            // is present. Compare those counters directly; never substitute a
            // native value for either missing side of the projected total.
            if (total is not { } observed)
            {
                missing++;
                missingNative += native.TotalTokens;
                missingResponses += native.Responses;
                if ((usage.Input ?? usage.Output) is long known)
                    missingT3 = (missingT3 ?? 0) + known;
            }
            else if (observed == native.TotalTokens
                     && Agrees(usage.Input, native.InputTokens) && Agrees(usage.Output, native.OutputTokens)
                     && Agrees(usage.Cached, native.CachedInputTokens) && Agrees(usage.Reasoning, native.ReasoningTokens)
                     && Agrees(usage.Created, native.CacheWriteTokens))
            {
                confirmed += observed;
                confirmedResponses += native.Responses;
            }
            else
            {
                mismatched++;
                mismatchNative += native.TotalTokens;
                mismatchResponses += native.Responses;
                mismatchT3 += observed;
                if (Math.Abs((decimal)observed - native.TotalTokens) * 100 > native.TotalTokens) aboveThreshold++;
            }
        }

        foreach (var (key, native) in ledger)
        {
            if (matched.Contains(key)) continue;
            nativeOnly += native.TotalTokens;
            nativeOnlyResponses += native.Responses;
            if (key.ThreadId.Length == 0 || key.TurnId.Length == 0) unkeyedResponses += native.Responses;
            compactionOnly += native.CompactionTokens;
            if (native.SessionKind is "subagent" or "fork")
            {
                subagentOnly += native.TotalTokens;
                subagentOnlyResponses += native.Responses;
            }
        }

        return new T3CodeOverlapTokens(confirmed, t3Only, nativeOnly, "turn_id", unmatched)
        {
            MatchedTurns = matched.Count,
            UnmatchedTurnsWithoutUsage = unmatchedWithoutUsage,
            UnmatchedTurnsWithoutKey = unmatchedWithoutKey,
            TurnBasisTurns = matched.Count,
            ConfirmedResponses = confirmedResponses,
            NativeOnlyResponses = nativeOnlyResponses,
            NativeOnlySubagentResponses = subagentOnlyResponses,
            NativeOnlyResponsesWithoutKey = unkeyedResponses,
            NativeOnlySubagentTokens = subagentOnly,
            NativeOnlyCompactionTokens = compactionOnly,
            Unverified = new(
                new(missing, missingNative) { NativeResponses = missingResponses, T3Tokens = missing == 0 ? 0 : missingT3 },
                new(mismatched, mismatchNative, mismatchT3, aboveThreshold) { NativeResponses = mismatchResponses })
        };

        static bool Agrees(long? projected, long? native) =>
            projected is null || native is null || projected == native;
    }

    private static string Normalize(string value) => value.Trim().ToLowerInvariant();
}
