using TokenScope.Core.Configuration;
using TokenScope.Core.Monitoring;

namespace TokenScope.Core.Collectors;

public sealed record CodexCollectorOptions
{
    public required string SessionsRoot { get; init; }
    public FixtureSources? Fixture { get; init; }
    public bool CaptureMessageContent { get; init; } = true;
    public bool EnableFileSystemWatcher { get; init; } = true;
    public int WarmSessionLimit { get; init; } = 16;
    public long ForegroundFullScanMaximumBytes { get; init; } = 16 * 1024 * 1024;
    public int HeadBytes { get; init; } = 128 * 1024;
    public int InitialTailBytes { get; init; } = 256 * 1024;
    public int MaximumTailBytes { get; init; } = 8 * 1024 * 1024;
    public int ColdMaximumTailBytes { get; init; } = 512 * 1024;
    public bool CaptureColdMessageContent { get; init; }
    public int IncrementalReadBytes { get; init; } = 64 * 1024 * 1024;
    public int ColdIndexDelayMilliseconds { get; init; } = 500;
    public int ColdIndexGatePollMilliseconds { get; init; } = 5000;
    public Func<bool>? CanRunColdIndex { get; init; }
    public bool DeferSourceLifecycleUntilColdIndex { get; init; }
    public RuntimeOperationMetrics? RuntimeMetrics { get; init; }
    public BackgroundMaintenanceCoordinator? MaintenanceCoordinator { get; init; }
    public int ChangeDebounceMilliseconds { get; init; } = 250;
    public int MaximumChangeDebounceMilliseconds { get; init; } = 2000;
    public int LiveTailDiagnosticIntervalMilliseconds { get; init; } = 30_000;
    public int PathRetryBaseMilliseconds { get; init; } = 1000;
    public int PathRetryMaximumMilliseconds { get; init; } = 30_000;
    public int ReconciliationFileLimit { get; init; } = 2048;
    public int ReconciliationTimeBudgetMilliseconds { get; init; } = 5000;
    public int WatcherReconciliationCooldownMilliseconds { get; init; } = 5000;
    public int WatcherRecoveryBaseMilliseconds { get; init; } = 5000;
    public int WatcherRecoveryActiveMaximumMilliseconds { get; init; } = 60_000;
    public int WatcherRecoveryIdleMaximumMilliseconds { get; init; } = 300_000;
    public Func<string, long, long, CancellationToken, Task>?
        AfterReadBeforeContinuityProofAsync { get; init; }

    /// <summary>
    /// Record every token_count.rate_limits reading (all limit ids, exact credit
    /// balance) in codex_rate_limit_observations, including a one-time resumable
    /// pass over existing .jsonl and .jsonl.zst rollouts that starts after a
    /// startup delay. Off unless the host enables it (the desktop app does).
    /// </summary>
    public bool EnableRateLimitObservations { get; init; }

    /// <summary>Null: the sessions root plus archived_sessions when the root is the default one.</summary>
    public IReadOnlyList<string>? RateLimitObservationRoots { get; init; }

    public TimeSpan RateLimitObservationStartupDelay { get; init; } = TimeSpan.FromSeconds(60);
}
