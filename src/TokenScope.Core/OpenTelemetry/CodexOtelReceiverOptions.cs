namespace TokenScope.Core.OpenTelemetry;

public sealed record CodexOtelReceiverOptions
{
    public const int DefaultMaximumRequestBodyBytes = 1024 * 1024;
    public const int DefaultMaximumRecordsPerRequest = 2048;
    public const int DefaultMaximumAttributesPerRecord = 128;

    public int MaximumRequestBodyBytes { get; init; } = DefaultMaximumRequestBodyBytes;
    public int MaximumRecordsPerRequest { get; init; } = DefaultMaximumRecordsPerRequest;
    public int MaximumAttributesPerRecord { get; init; } = DefaultMaximumAttributesPerRecord;

    internal void Validate()
    {
        if (MaximumRequestBodyBytes is < 4096 or > 16 * 1024 * 1024)
        {
            throw new ArgumentOutOfRangeException(
                nameof(MaximumRequestBodyBytes),
                "The OTLP request-body limit must be between 4 KiB and 16 MiB.");
        }

        if (MaximumRecordsPerRequest is < 1 or > 10_000)
        {
            throw new ArgumentOutOfRangeException(
                nameof(MaximumRecordsPerRequest),
                "The OTLP record limit must be between 1 and 10,000.");
        }

        if (MaximumAttributesPerRecord is < 8 or > 512)
        {
            throw new ArgumentOutOfRangeException(
                nameof(MaximumAttributesPerRecord),
                "The per-record OTLP attribute limit must be between 8 and 512.");
        }
    }
}
