using TokenScope.Core.Domain;

namespace TokenScope.Core.T3Code;

/// <summary>
/// Overlap between the T3 view and the native ledgers over the same window,
/// day boundary and scope (overlap-coverage contract §2). Codex tokens are
/// filled by WS-E from the per-response ledger; Claude tokens by WS-C.
/// A value that cannot be computed is a <see cref="T3CodeUnavailable"/>
/// object, never zero.
/// </summary>
public sealed record T3CodeOverlap(
    DateTimeOffset? From,
    DateTimeOffset To,
    string TimeZone,
    string Scope,
    object CodexTokens)
{
    public object? ClaudeTokens { get; init; }
}

/// <summary>
/// Join on native thread + turn, then compare the unmodified projection
/// with unique responses in the same window. Unverified matches belong to
/// neither confirmed nor either one-sided category.
/// </summary>
public sealed record T3CodeOverlapTokens(
    long Confirmed,
    long T3Only,
    long NativeOnly,
    string Basis,
    int UnmatchedTurns)
{
    public CodexOverlapUnverified Unverified { get; init; } = new(new(0, 0), new(0, 0, 0, 0));
    public int MatchedTurns { get; init; }
    public int UnmatchedTurnsWithoutUsage { get; init; }
    public int UnmatchedTurnsWithoutKey { get; init; }
    public int ResponseBasisTurns { get; init; }
    public int TurnBasisTurns { get; init; }
    // Native ledger rows, not the number of T3 turns or matched keys.
    public long ConfirmedResponses { get; init; }
    public long NativeOnlyResponses { get; init; }
    public long NativeOnlySubagentResponses { get; init; }
    public long NativeOnlyResponsesWithoutKey { get; init; }
    public long NativeResponses => ConfirmedResponses + NativeOnlyResponses
        + Unverified.T3MissingUsage.NativeResponses + Unverified.Mismatched.NativeResponses;
    public long NativeOnlySubagentTokens { get; init; }
    public long NativeOnlyCompactionTokens { get; init; }
}

public sealed record CodexOverlapUnverified(
    CodexOverlapMissingUsage T3MissingUsage, CodexOverlapMismatch Mismatched);

public sealed record CodexOverlapMissingUsage(int Spans, long NativeTokens)
{
    public long NativeResponses { get; init; }
    // Only counters reported by T3 itself, before native gap recovery.
    public long? T3Tokens { get; init; }
}

public sealed record CodexOverlapMismatch(int Spans, long NativeTokens, long T3Tokens, int AboveThresholdSpans)
{
    public long NativeResponses { get; init; }
    // Diagnostic magnitude only. No discrepancy is accepted as a match.
    public string Threshold => "1%";
}

public sealed record T3CodeUnavailable(string ReasonCode, string Detail)
{
    public bool Unavailable => true;
}

/// <summary>Per native turn totals from the Codex per-response ledger.</summary>
public sealed record CodexTurnLedgerTotals(
    string ThreadId,
    string TurnId,
    int Responses,
    long TotalTokens,
    long CompactionTokens,
    IReadOnlyList<string> Models,
    string SessionKind)
{
    public long? InputTokens { get; init; }
    public long? OutputTokens { get; init; }
    public long? CachedInputTokens { get; init; }
    public long? ReasoningTokens { get; init; }
    public long? CacheWriteTokens { get; init; }
}

/// <summary>Native Codex evidence available to the T3 view.</summary>
public interface ICodexTurnLedger
{
    Task<IReadOnlyDictionary<(string ThreadId, string TurnId), CodexTurnLedgerTotals>> GetTurnsAsync(
        IReadOnlyCollection<(string ThreadId, string TurnId)> turns,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<CodexTurnLedgerTotals>> GetTurnsInWindowAsync(
        DateTimeOffset? from,
        DateTimeOffset to,
        CancellationToken cancellationToken);

    Task<SourceCoverage> GetCoverageAsync(CancellationToken cancellationToken);
}
