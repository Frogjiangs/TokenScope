using TokenScope.Core.Parsing;

namespace TokenScope.Core.Domain;

internal readonly record struct CanonicalSessionIdentityDecision(
    string CanonicalSessionId,
    string? FileNameSessionId,
    string? MetadataSessionId,
    bool UsesFallback,
    bool MetadataMismatch)
{
    public bool MetadataMatchesCanonical =>
        MetadataSessionId is not null
        && string.Equals(
            MetadataSessionId,
            CanonicalSessionId,
            StringComparison.OrdinalIgnoreCase);
}

internal static class CanonicalSessionIdentity
{
    public static CanonicalSessionIdentityDecision Resolve(
        string sourcePath,
        string? metadataSessionId)
    {
        var fileNameSessionId = ExtractFromPath(sourcePath);
        var normalizedMetadataSessionId =
            TryNormalize(metadataSessionId, out var normalized)
                ? normalized
                : null;
        var usesFallback =
            fileNameSessionId is null
            && normalizedMetadataSessionId is null;
        var canonicalSessionId =
            fileNameSessionId
            ?? normalizedMetadataSessionId
            ?? CreateFallback(sourcePath);

        return new CanonicalSessionIdentityDecision(
            canonicalSessionId,
            fileNameSessionId,
            normalizedMetadataSessionId,
            usesFallback,
            fileNameSessionId is not null
            && normalizedMetadataSessionId is not null
            && !string.Equals(
                fileNameSessionId,
                normalizedMetadataSessionId,
                StringComparison.OrdinalIgnoreCase));
    }

    public static string? ExtractFromPath(string path)
    {
        var stem = GetRolloutStem(path);
        if (stem.Length < 36
            || !TryNormalize(stem[^36..], out var normalized))
        {
            return null;
        }

        // Modern paginated rollouts end in <session UUID>_<page UUID>.
        if (GetPageId(path) is not null)
            return Guid.Parse(stem[^73..^37]).ToString("D");
        return normalized;
    }

    public static string? GetPageId(string path)
    {
        var stem = GetRolloutStem(path);
        return stem.StartsWith("rollout-", StringComparison.OrdinalIgnoreCase)
            && stem.Length >= 74 && stem[^37] == '_'
            && TryNormalize(stem[^73..^37], out _)
            && TryNormalize(stem[^36..], out var pageId)
                ? pageId : null;
    }

    private static string GetRolloutStem(string path)
    {
        var logicalPath = path.EndsWith(".jsonl.zst", StringComparison.OrdinalIgnoreCase)
            ? path[..^4]
            : path;
        return Path.GetFileNameWithoutExtension(logicalPath);
    }

    // The ledger requires a unique (session, ordinal). Local file checkpoints
    // retain sequential ordinals; paginated ledger ordinals occupy the upper half
    // of positive Int64. A page allows 2^20 records. Hash collisions are caught
    // by the existing same-key semantic-conflict quarantine, never summed.
    public static long LedgerOrdinal(string path, long localOrdinal)
    {
        if (GetPageId(path) is not { } pageId) return localOrdinal;
        if (localOrdinal < 0 || localOrdinal >= (1L << 20))
            throw new InvalidDataException("Paginated token ordinal exceeds the supported page budget.");
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(pageId));
        var pageBits = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(hash) & ((1UL << 42) - 1);
        return (long)((1UL << 62) | (pageBits << 20) | (ulong)localOrdinal);
    }

    public static string CreateFallback(string path)
    {
        var normalizedPath = Path.GetFullPath(path);
        if (OperatingSystem.IsWindows())
        {
            normalizedPath = normalizedPath.ToUpperInvariant();
        }

        return "file-"
               + EventKeyFactory.Create(normalizedPath, string.Empty)[..24]
                   .ToLowerInvariant();
    }

    public static bool IsFallback(string sessionId)
    {
        return sessionId.StartsWith("file-", StringComparison.Ordinal);
    }

    public static bool TryNormalize(string? value, out string normalized)
    {
        if (Guid.TryParse(value, out var parsed))
        {
            normalized = parsed.ToString("D");
            return true;
        }

        normalized = string.Empty;
        return false;
    }
}
