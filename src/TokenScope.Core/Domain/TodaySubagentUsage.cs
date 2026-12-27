namespace TokenScope.Core.Domain;

/// <summary>
/// The local calendar-day subset of the active exact ledger. Attributed and
/// unsplit rows both belong to TodaySubagentTokens. Unknown roles do not.
/// </summary>
public sealed record TodaySubagentUsage(
    DateTimeOffset TodayFrom, DateTimeOffset To, string TimeZoneId, int LedgerGeneration,
    long ExactTokens, long TodaySubagentTokens, long AttributedTokens, long UnsplitTokens,
    long UnverifiedTokens, long OtherTokens, IReadOnlyList<SubagentUsageRow> Rows)
{
    public int SchemaVersion => 1;
    public string Provider => "codex";
    public string Scope => "local_all_accounts";
}

/// <summary>
/// One child, task and model in one hour. First/last are actual ledger
/// observations, not an activity interval. Calls is null without a unique
/// response match; a collaboration event or call ID never supplies this count.
/// </summary>
public sealed record SubagentUsageRow(
    string Status, string? TaskKey, string? TaskTitle, string SessionKey,
    string? ModelId, string ModelSource, DateTimeOffset FirstAt, DateTimeOffset LastAt,
    long Tokens, int Records, int? Calls, IReadOnlyList<string> Reasons);
