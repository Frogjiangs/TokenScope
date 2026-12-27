using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using TokenScope.Core.Domain;

namespace TokenScope.Core.Parsing;

public static class EventKeyFactory
{
    public static string Create(string sourcePath, string line)
    {
        var sourceBytes = Encoding.UTF8.GetBytes(sourcePath);
        var lineBytes = Encoding.UTF8.GetBytes(line);
        var combined = new byte[sourceBytes.Length + 1 + lineBytes.Length];
        Buffer.BlockCopy(sourceBytes, 0, combined, 0, sourceBytes.Length);
        combined[sourceBytes.Length] = 0;
        Buffer.BlockCopy(lineBytes, 0, combined, sourceBytes.Length + 1, lineBytes.Length);
        return Convert.ToHexString(SHA256.HashData(combined));
    }

    // This identifies the legacy poll bucket, not a Codex account.
    internal static string CreateCodexQuotaPoll(string source, string windowName,
        DateTimeOffset? resetsAt, DateTimeOffset fetchedAt)
    {
        var resetCycle = resetsAt?.ToUniversalTime().ToString("O", System.Globalization.CultureInfo.InvariantCulture)
            ?? "reset-unknown";
        return Create("codex-app-server-quota",
            $"{source.Trim().ToLowerInvariant()}|{windowName.Trim().ToLowerInvariant()}|{resetCycle}|"
            + fetchedAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm'Z'", System.Globalization.CultureInfo.InvariantCulture));
    }

    public static string CreateLogicalToken(
        string provider,
        string canonicalSessionId,
        long tokenOrdinal)
    {
        if (tokenOrdinal < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(tokenOrdinal));
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendPart(hash, "tokenscope.logical-token.v2");
        AppendPart(hash, provider.Trim().ToLowerInvariant());
        AppendPart(hash, canonicalSessionId.Trim().ToLowerInvariant());
        Span<byte> ordinalBytes = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64LittleEndian(ordinalBytes, tokenOrdinal);
        hash.AppendData(ordinalBytes);
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    public static string CreateTokenSemanticFingerprint(
        DateTimeOffset timestamp,
        TokenUsage total,
        TokenUsage? last,
        long? contextWindow)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendPart(hash, "tokenscope.token-semantic.v1");
        AppendPart(hash, timestamp.UtcDateTime.ToString("O"));
        AppendUsage(hash, total);
        AppendNullableUsage(hash, last);
        AppendNullableInt64(hash, contextWindow);
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    public static string CreateTokenRowKey(
        int qualityEpoch,
        string provider,
        string logicalEventKey)
    {
        if (qualityEpoch < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(qualityEpoch));
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendPart(hash, "tokenscope.token-row.v2");
        AppendInt64(hash, qualityEpoch);
        AppendPart(hash, provider.Trim().ToLowerInvariant());
        AppendPart(hash, logicalEventKey);
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static void AppendPart(IncrementalHash hash, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        Span<byte> lengthBytes = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(lengthBytes, bytes.Length);
        hash.AppendData(lengthBytes);
        hash.AppendData(bytes);
    }

    private static void AppendUsage(IncrementalHash hash, TokenUsage usage)
    {
        AppendInt64(hash, usage.InputTokens);
        AppendInt64(hash, usage.CachedInputTokens);
        AppendInt64(hash, usage.CacheWriteInputTokens);
        AppendInt64(hash, usage.OutputTokens);
        AppendInt64(hash, usage.ReasoningOutputTokens);
        AppendInt64(hash, usage.ReportedTotalTokens);
    }

    private static void AppendNullableUsage(IncrementalHash hash, TokenUsage? usage)
    {
        hash.AppendData([usage is null ? (byte)0 : (byte)1]);
        if (usage is not null)
        {
            AppendUsage(hash, usage);
        }
    }

    private static void AppendNullableInt64(IncrementalHash hash, long? value)
    {
        hash.AppendData([value.HasValue ? (byte)1 : (byte)0]);
        if (value.HasValue)
        {
            AppendInt64(hash, value.Value);
        }
    }

    private static void AppendInt64(IncrementalHash hash, long value)
    {
        Span<byte> bytes = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, value);
        hash.AppendData(bytes);
    }
}
