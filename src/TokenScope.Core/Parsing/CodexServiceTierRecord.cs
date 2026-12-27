using System.Globalization;
using System.Text.Json;

namespace TokenScope.Core.Parsing;

/// <summary>
/// Reads the service tier from Codex <c>thread_settings_applied</c> events.
/// Codex writes one before every turn, so the tier in effect for a token
/// record is the latest one earlier in the same session. "priority" is Fast
/// mode, which draws the included plan allowance faster than Standard.
/// </summary>
internal static class CodexServiceTierRecord
{
    private const int MaximumTierLength = 32;

    public static bool IsCandidate(string line) =>
        line.Contains("\"thread_settings_applied\"", StringComparison.Ordinal)
        || line.Contains("\"turn_context\"", StringComparison.Ordinal);

    public static bool TryParse(string line, out DateTimeOffset observedAt, out string serviceTier) =>
        TryParseContext(line, out observedAt, out serviceTier, out _)
        && serviceTier.Length > 0;

    public static bool TryParseContext(
        string line, out DateTimeOffset observedAt, out string serviceTier, out string? model,
        long? historyStartOrdinal = null)
    {
        observedAt = default;
        serviceTier = string.Empty;
        model = null;
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (historyStartOrdinal is > 0
                && (!root.TryGetProperty("ordinal", out var ordinal)
                    || !ordinal.TryGetInt64(out var value) || value < historyStartOrdinal))
                return false;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("payload", out var payload)
                || payload.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("timestamp", out var timestamp)
                || timestamp.ValueKind != JsonValueKind.String
                || !DateTimeOffset.TryParse(timestamp.GetString(), CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out observedAt))
                return false;
            JsonElement settings;
            if (IsString(root, "type", "turn_context"))
                settings = payload;
            else if (IsString(root, "type", "event_msg")
                && IsString(payload, "type", "thread_settings_applied")
                && payload.TryGetProperty("thread_settings", out settings)
                && settings.ValueKind == JsonValueKind.Object)
            {
                // A full settings snapshot without a model is unknown at this
                // turn; it must not silently inherit a previous model.
                model = string.Empty;
            }
            else return false;
            if (settings.TryGetProperty("model", out var modelValue))
                model = modelValue.ValueKind == JsonValueKind.String
                    ? modelValue.GetString()?.Trim().ToLowerInvariant() ?? string.Empty
                    : string.Empty;
            if (settings.TryGetProperty("service_tier", out var tier)
                && tier.ValueKind == JsonValueKind.String)
            {
                var normalized = tier.GetString()?.Trim().ToLowerInvariant() ?? string.Empty;
                serviceTier = normalized.Length > MaximumTierLength ? normalized[..MaximumTierLength] : normalized;
            }
            return serviceTier.Length > 0 || model is not null;
        }
        catch (JsonException) { return false; }
    }

    public static long? ReadHistoryStartOrdinal(string leadingLine)
    {
        try
        {
            using var document = JsonDocument.Parse(leadingLine);
            var root = document.RootElement;
            return IsString(root, "type", "session_meta")
                && root.TryGetProperty("payload", out var payload)
                && payload.TryGetProperty("subagent_history_start_ordinal", out var ordinal)
                && ordinal.TryGetInt64(out var value) && value > 0 ? value : null;
        }
        catch (JsonException) { return null; }
    }

    private static bool IsString(JsonElement element, string name, string expected) =>
        element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
        && string.Equals(value.GetString(), expected, StringComparison.Ordinal);
}
