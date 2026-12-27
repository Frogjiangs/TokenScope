namespace TokenScope.Core.OpenTelemetry;

public sealed record CodexOtelRuntimeOptions
{
    public static readonly TimeSpan DefaultSummaryWindow = TimeSpan.FromHours(24);
    public static readonly TimeSpan DefaultSummaryCacheDuration = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan DefaultRetentionAge = TimeSpan.FromDays(14);
    public static readonly TimeSpan DefaultInitialRetentionDelay = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan DefaultRetentionInterval = TimeSpan.FromHours(6);
    public static readonly TimeSpan DefaultReceiverRetryInterval = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan DefaultTelemetryStaleAfter = TimeSpan.FromMinutes(5);
    public const long DefaultMaximumRetainedEvents = 250_000;

    public TimeSpan SummaryWindow { get; init; } = DefaultSummaryWindow;
    public TimeSpan SummaryCacheDuration { get; init; } = DefaultSummaryCacheDuration;
    public TimeSpan RetentionAge { get; init; } = DefaultRetentionAge;
    public TimeSpan InitialRetentionDelay { get; init; } = DefaultInitialRetentionDelay;
    public TimeSpan RetentionInterval { get; init; } = DefaultRetentionInterval;
    public TimeSpan ReceiverRetryInterval { get; init; } = DefaultReceiverRetryInterval;
    public TimeSpan TelemetryStaleAfter { get; init; } = DefaultTelemetryStaleAfter;
    public long MaximumRetainedEvents { get; init; } = DefaultMaximumRetainedEvents;
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;
    public Func<string, CancellationToken, Task<string>> SecretLoaderAsync { get; init; } =
        CodexOtelSecretStore.LoadOrCreateAsync;

    internal void Validate()
    {
        if (SummaryWindow <= TimeSpan.Zero || SummaryWindow > TimeSpan.FromDays(30))
        {
            throw new ArgumentOutOfRangeException(
                nameof(SummaryWindow),
                "The default OTel summary window must be between zero and 30 days.");
        }

        if (SummaryCacheDuration < TimeSpan.Zero
            || SummaryCacheDuration > TimeSpan.FromMinutes(10))
        {
            throw new ArgumentOutOfRangeException(
                nameof(SummaryCacheDuration),
                "The OTel summary cache duration must be between zero and 10 minutes.");
        }

        if (RetentionAge <= TimeSpan.Zero || RetentionAge > TimeSpan.FromDays(365))
        {
            throw new ArgumentOutOfRangeException(
                nameof(RetentionAge),
                "The OTel raw-event retention age must be between zero and 365 days.");
        }

        if (InitialRetentionDelay < TimeSpan.Zero
            || InitialRetentionDelay > TimeSpan.FromHours(1))
        {
            throw new ArgumentOutOfRangeException(
                nameof(InitialRetentionDelay),
                "The initial OTel retention delay must be between zero and one hour.");
        }

        if (RetentionInterval <= TimeSpan.Zero
            || RetentionInterval > TimeSpan.FromDays(1))
        {
            throw new ArgumentOutOfRangeException(
                nameof(RetentionInterval),
                "The OTel retention interval must be between zero and one day.");
        }

        if (ReceiverRetryInterval <= TimeSpan.Zero
            || ReceiverRetryInterval > TimeSpan.FromSeconds(60))
        {
            throw new ArgumentOutOfRangeException(
                nameof(ReceiverRetryInterval),
                "The OTel receiver retry interval must be between zero and 60 seconds.");
        }

        if (TelemetryStaleAfter <= TimeSpan.Zero
            || TelemetryStaleAfter > TimeSpan.FromDays(1))
        {
            throw new ArgumentOutOfRangeException(
                nameof(TelemetryStaleAfter),
                "The OTel telemetry freshness window must be between zero and one day.");
        }

        if (MaximumRetainedEvents is < 1 or > 10_000_000)
        {
            throw new ArgumentOutOfRangeException(
                nameof(MaximumRetainedEvents),
                "The OTel raw-event row limit must be between 1 and 10,000,000.");
        }

        ArgumentNullException.ThrowIfNull(TimeProvider);
        ArgumentNullException.ThrowIfNull(SecretLoaderAsync);
    }
}
