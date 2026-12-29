using TokenScope.Core.Domain;

namespace TokenScope.Core.Ingestion;

internal sealed class CodexSessionState
{
    public SemaphoreSlim Gate { get; } = new(1, 1);
    public required string SourcePath { get; init; }
    public required string SessionId { get; set; }
    public string? FileNameSessionId { get; init; }
    public bool SessionIdentityLocked { get; set; }
    public bool HasSeenValidSessionMeta { get; set; }
    public bool HasReportedSessionIdentityConflict { get; set; }
    public bool HasReportedFileNameIdentityMismatch { get; set; }
    public bool HasReportedInvalidSessionIdentity { get; set; }
    public bool HasSeenCanonicalSessionMeta { get; set; }
    public bool SawNonCanonicalSessionMetaBeforeCanonical { get; set; }
    public bool AwaitingCanonicalSessionMeta { get; set; }
    public bool ForkAncestryConfigured { get; set; }
    public bool ForkDeclared { get; set; }
    public bool ForkPrefixComplete { get; set; }
    public bool CommittedForkPrefixComplete { get; set; }
    public bool HasForkBootstrapGap { get; set; }
    public bool HasQuarantinedConflict { get; set; }
    public bool HasReportedForkBootstrapGap { get; set; }
    public string? ForkedFromSessionId { get; set; }
    public string? ParentSessionId { get; set; }
    public string SessionKind { get; set; } = "root";
    public string? ThreadSource { get; set; }
    public string? AgentNickname { get; set; }
    public string? AgentRole { get; set; }
    public string? AgentPath { get; set; }
    public int? AgentDepth { get; set; }
    public TokenUsage? ForkAnchor { get; set; }
    public bool ForkAnchorTrusted { get; set; }
    public string? ProjectPath { get; set; }
    public DateTimeOffset ProjectPathObservedAt { get; set; } = DateTimeOffset.MinValue;
    public int ProjectPathEvidenceRank { get; set; }
    public string? Model { get; set; }
    public string? CliVersion { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset LastEventAt { get; set; }
    public TokenUsage TotalUsage { get; set; } = TokenUsage.Empty;
    public TokenUsage? LastUsage { get; set; }
    public TokenUsage? PreviousTotalForDelta { get; set; }
    public DateTimeOffset LastTokenEventAt { get; set; } = DateTimeOffset.MinValue;
    public long? ContextWindow { get; set; }
    public QuotaWindow? PrimaryQuota { get; set; }
    public QuotaWindow? SecondaryQuota { get; set; }
    public string Coverage { get; set; } = "tail_snapshot";

    public SessionSnapshot ToSnapshot()
    {
        var project = ProjectIdentityResolver.Resolve(ProjectPath, SessionId);
        return new SessionSnapshot
        {
            Provider = "codex",
            SessionId = SessionId,
            SourcePath = SourcePath,
            ParentSessionId = ParentSessionId,
            SessionKind = SessionKind,
            ThreadSource = ThreadSource,
            AgentNickname = AgentNickname,
            AgentRole = AgentRole,
            AgentPath = AgentPath,
            AgentDepth = AgentDepth,
            ProjectPath = ProjectPath,
            ProjectName = project.DisplayName,
            Project = project,
            Model = Model,
            CliVersion = CliVersion,
            StartedAt = StartedAt,
            LastEventAt = LastEventAt == default ? DateTimeOffset.UtcNow : LastEventAt,
            TotalUsage = TotalUsage,
            LastUsage = LastUsage,
            ContextWindow = ContextWindow,
            PrimaryQuota = PrimaryQuota,
            SecondaryQuota = SecondaryQuota,
            Coverage = HasForkBootstrapGap ? "fork_partial" : Coverage,
            Provenance = ProvenanceGrade.LocalExact
        };
    }
}
