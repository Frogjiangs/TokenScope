namespace TokenScope.Core.Domain;

/// <summary>
/// Unread or skipped source material (overlap-coverage contract §2). A null
/// count means it could not be computed (see the matching sources[] entry),
/// never zero.
/// </summary>
public sealed record SourceCoverageUnreadFiles(
    int? CodexZst,
    long? CodexOversizedLines)
{
    /// <summary>Filled by the Claude side (WS-C); null when not reported here.</summary>
    public int? ClaudeRootsMissing { get; init; }
}

public sealed record SourceCoverageEntry(string Source, string Status, string Detail);

public sealed record SourceCoverage(
    SourceCoverageUnreadFiles UnreadFiles,
    IReadOnlyList<SourceCoverageEntry> Sources);
