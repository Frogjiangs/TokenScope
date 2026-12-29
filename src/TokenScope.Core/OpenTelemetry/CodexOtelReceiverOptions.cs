namespace TokenScope.Core.OpenTelemetry;

public sealed record CodexOtelReceiverOptions
{
    public const int DefaultMaximumRequestBodyBytes = 1024 * 1024;
    public const int MaximumCompressedBodyBytes = 2 * 1024 * 1024;
    public const int MaximumDecompressedBodyBytes = 8 * 1024 * 1024;
    public const int DefaultMaximumRecordsPerRequest = 2048;
    public const int DefaultMaximumAttributesPerRecord = 128;

    private int? _requestLimit;
    public int MaximumRequestBodyBytes
    {
        get => _requestLimit ?? DefaultMaximumRequestBodyBytes;
        init => _requestLimit = value;
    }

    public int MaximumRecordsPerRequest { get; init; } = DefaultMaximumRecordsPerRequest;
    public int MaximumAttributesPerRecord { get; init; } = DefaultMaximumAttributesPerRecord;

    // Retain the legacy identity limit and respect lower limits on custom receivers.
    internal int WireLimit(string? encoding) =>
        string.Equals(encoding?.Trim(), "gzip", StringComparison.OrdinalIgnoreCase)
            ? Math.Min(_requestLimit ?? MaximumCompressedBodyBytes, MaximumCompressedBodyBytes)
            : MaximumRequestBodyBytes;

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
