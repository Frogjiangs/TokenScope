using System.Globalization;
using System.Text.Json;

namespace TokenScope.Core.OpenTelemetry;

internal sealed partial class UniversalOtlpNormalizer
{
    private const long MaximumTokenCount = 1_000_000_000_000;

    private static string? Identifier(string? value) =>
        value is { Length: > 0 and <= 192 }
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':' or '/')
            ? value : null;

    private static bool TryNumber(JsonElement element, out decimal number)
    {
        number = 0;
        return element.ValueKind switch
        {
            JsonValueKind.Number => element.TryGetDecimal(out number),
            JsonValueKind.String => decimal.TryParse(element.GetString(),
                NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign | NumberStyles.AllowExponent,
                CultureInfo.InvariantCulture, out number),
            _ => false
        };
    }

    private static bool TryTokenCount(JsonElement element, out long count)
    {
        count = 0;
        if (!TryNumber(element, out var number) || number is < 0 or > MaximumTokenCount
            || decimal.Truncate(number) != number)
        {
            return false;
        }
        count = (long)number;
        return true;
    }

    private static long? TimestampNanos(JsonElement record, string key)
    {
        var value = Field(record, key);
        if (!TryNumber(value, out var nanos) || nanos is <= 0 or > long.MaxValue
            || decimal.Truncate(nanos) != nanos)
        {
            return null;
        }
        return (long)nanos;
    }

    // Decode resource strings once, regardless of how many records share them.
    private sealed class Resource(Attributes values)
    {
        public bool Valid { get; } = values.Valid;
        public string? Service { get; } = values.Identifier("service.name");
        public string? Version { get; } = values.Identifier("service.version");
        public string? Harness { get; } = values.Identifier("harness.name") ?? values.Identifier("tokenscope.harness");
        public string? Provider { get; } = values.Identifier("gen_ai.provider.name") ?? values.Identifier("gen_ai.system");
        public string? Session { get; } = values.Identifier("session.id");
        public string? Server { get; } = values.Identifier("server.address");
    }

    private sealed class Attributes
    {
        // Do not enumerate or materialize values of unknown keys, log bodies, span
        // names, span events, prompts, messages, tool payloads or exception text.
        private static readonly HashSet<string> Allowed = new(StringComparer.Ordinal)
        {
            "service.name", "service.version", "harness.name", "tokenscope.harness",
            "event.name", "event.timestamp", "session.id", "session_id", "model", "duration_ms", "cost_usd",
            "server.address", "provider", "provider_name", "http.response.status_code",
            "gen_ai.provider.name", "gen_ai.system", "gen_ai.operation.name", "gen_ai.agent.name",
            "gen_ai.request.model", "gen_ai.response.model", "gen_ai.response.id", "gen_ai.conversation.id",
            "gen_ai.usage.input_tokens", "gen_ai.usage.output_tokens", "gen_ai.usage.reasoning_tokens",
            "gen_ai.usage.cache_read.input_tokens", "gen_ai.usage.cache_creation.input_tokens",
            "gen_ai.usage.cache_read", "gen_ai.usage.cache_creation", "gen_ai.token.type",
            "input_tokens", "output_tokens", "cache_read_tokens", "cache_creation_tokens",
            "input_token_count", "output_token_count", "cached_content_token_count",
            "thoughts_token_count", "tool_token_count", "total_token_count"
        };

        private readonly Dictionary<string, JsonElement> _values = new(StringComparer.Ordinal);
        public bool Valid { get; private set; } = true;
        public bool IsGenAi { get; private set; }

        public static Attributes Read(JsonElement record, int maximum)
        {
            var result = new Attributes();
            var attributes = Field(record, "attributes");
            if (attributes.ValueKind == JsonValueKind.Undefined)
            {
                return result;
            }
            if (attributes.ValueKind != JsonValueKind.Array || attributes.GetArrayLength() > maximum)
            {
                result.Valid = false;
                return result;
            }

            foreach (var attribute in attributes.EnumerateArray())
            {
                var key = Text(Field(attribute, "key"));
                if (key is null)
                {
                    result.Valid = false;
                    continue;
                }
                if (!Allowed.Contains(key)) continue;

                result.IsGenAi |= key.StartsWith("gen_ai.", StringComparison.Ordinal);
                var value = Field(attribute, "value");
                if (value.ValueKind != JsonValueKind.Object || !result._values.TryAdd(key, value))
                {
                    result.Valid = false;
                }
            }
            return result;
        }

        public string? Identifier(string key) =>
            _values.TryGetValue(key, out var value)
                ? UniversalOtlpNormalizer.Identifier(Text(Field(value, "stringValue"))) : null;

        public long? EventUtcTicks()
        {
            if (!_values.TryGetValue("event.timestamp", out var value)) return null;
            var stamp = Field(value, "stringValue");
            return stamp.ValueKind == JsonValueKind.String && stamp.TryGetDateTimeOffset(out var instant)
                ? instant.UtcTicks : null;
        }

        public long? Count(string key)
        {
            if (!_values.TryGetValue(key, out var value)) return null;
            if (TryTokenCount(Scalar(value), out var count)) return count;
            Valid = false;
            return null;
        }

        public decimal? Cost()
        {
            if (!_values.TryGetValue("cost_usd", out var value)) return null;
            if (TryNumber(Scalar(value), out var cost) && cost is >= 0 and <= 1_000_000_000) return cost;
            Valid = false;
            return null;
        }

        private static JsonElement Scalar(JsonElement value)
        {
            var fields = value.EnumerateObject();
            if (!fields.MoveNext()) return default;
            var field = fields.Current;
            return !fields.MoveNext() && field.Name is ("intValue" or "doubleValue" or "stringValue")
                ? field.Value : default;
        }
    }
}
