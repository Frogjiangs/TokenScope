using System.Text.Json;
using TokenScope.Core.Contracts;

namespace TokenScope.Core.Parsing;

public enum CodexTokenEnvelopeClassification
{
    NonToken,
    Token,
    Unclassifiable
}

public static class CodexTokenEnvelopeClassifier
{
    public const string CurrentOrdinalContract =
        CodexSemanticContract.TokenOrdinalContractId;
    public const string LegacyOrdinalContract =
        CodexSemanticContract.LegacyTokenOrdinalContractId;
    public const string UntrustedOrdinalContract =
        CodexSemanticContract.UntrustedTokenOrdinalContractId;

    public static CodexTokenEnvelopeClassification Classify(string line)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("type", out var type)
                || type.ValueKind != JsonValueKind.String
                || !string.Equals(
                    type.GetString(),
                    "event_msg",
                    StringComparison.Ordinal)
                || !root.TryGetProperty("payload", out var payload)
                || payload.ValueKind != JsonValueKind.Object
                || !payload.TryGetProperty("type", out var payloadType)
                || payloadType.ValueKind != JsonValueKind.String
                || !string.Equals(
                    payloadType.GetString(),
                    "token_count",
                    StringComparison.Ordinal))
            {
                return CodexTokenEnvelopeClassification.NonToken;
            }

            if (payload.TryGetProperty("info", out var info)
                && info.ValueKind == JsonValueKind.Null)
            {
                // Quota-only token_count envelopes do not contain a token
                // observation and must not consume the shared logical ordinal.
                return CodexTokenEnvelopeClassification.NonToken;
            }

            return CodexTokenEnvelopeClassification.Token;
        }
        catch (JsonException)
        {
            return CodexTokenEnvelopeClassification.Unclassifiable;
        }
    }
}
