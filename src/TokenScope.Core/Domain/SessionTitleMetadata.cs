namespace TokenScope.Core.Domain;

public sealed record SessionTitleMetadata(
    string Provider,
    string SessionId,
    string Title,
    string Source,
    DateTimeOffset UpdatedAt,
    long LineOrdinal);

public sealed record SessionTitleIndexRefreshResult(
    string State,
    long ByteOffset,
    int ParsedLines,
    int ParseErrors,
    bool PendingPartialLine,
    bool ReachedCurrentEnd,
    bool SnapshotChanged);

public sealed record SessionTitleCoverageSnapshot(
    long EligibleRootSessions,
    long OfficialTitleSessions)
{
    public long PendingRootSessions =>
        Math.Max(0, EligibleRootSessions - OfficialTitleSessions);

    public double CoveragePercent =>
        EligibleRootSessions == 0
            ? 100
            : Math.Clamp(
                OfficialTitleSessions * 100d / EligibleRootSessions,
                0,
                100);
}
