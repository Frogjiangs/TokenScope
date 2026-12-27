using System.Globalization;
using System.Text;
using System.Text.Json;
using TokenScope.Core.Domain;
using TokenScope.Core.OpenTelemetry;

namespace TokenScope.Core.Collectors;

/// <summary>
/// Reads account/usage/read as optional account activity. Unsupported account
/// modes degrade locally; they never block or alter JSONL-derived exact usage.
/// </summary>
public sealed class CodexAppServerAccountUsageClient
{
    private readonly CodexAppServerOneShotClient _rpc;

    public CodexAppServerAccountUsageClient(
        CodexCliExecutableResolver? resolver = null,
        CodexAppServerQuotaClientOptions? options = null,
        TimeProvider? timeProvider = null)
    {
        var selectedOptions = options ?? new CodexAppServerQuotaClientOptions();
        if (selectedOptions.RequestTimeout <= TimeSpan.Zero
            || selectedOptions.RequestTimeout > TimeSpan.FromMinutes(1))
        {
            throw new ArgumentOutOfRangeException(nameof(options));
        }

        if (selectedOptions.MaximumResponseLineCharacters is < 1024 or > 8 * 1024 * 1024)
        {
            throw new ArgumentOutOfRangeException(nameof(options));
        }

        _rpc = new CodexAppServerOneShotClient(
            resolver ?? new CodexCliExecutableResolver(),
            selectedOptions,
            timeProvider ?? TimeProvider.System);
    }

    public async Task<OfficialAccountActivitySnapshot> FetchAsync(
        CancellationToken cancellationToken = default)
    {
        var response = await _rpc.ExecuteAsync(
            "account/usage/read",
            "tokenscope-account-usage-read",
            "account_usage",
            cancellationToken);
        if (response.FailureCode is not null)
        {
            return Degraded(
                response.FailureCode,
                response.FetchedAt,
                response.CliVersion);
        }

        return ParseResult(
            response.ResultJson!,
            response.FetchedAt,
            response.CliVersion);
    }

    public static OfficialAccountActivitySnapshot ParseResult(
        string resultJson,
        DateTimeOffset fetchedAt,
        string? cliVersion = null)
    {
        try
        {
            using var document = JsonDocument.Parse(resultJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return Degraded("account_usage_missing", fetchedAt, cliVersion);
            }

            var issues = new List<string>();
            OfficialAccountActivitySummary? summary = null;
            if (!root.TryGetProperty("summary", out var summaryElement)
                || summaryElement.ValueKind is JsonValueKind.Null
                    or JsonValueKind.Undefined)
            {
                issues.Add("account_usage_summary_absent");
            }
            else if (summaryElement.ValueKind != JsonValueKind.Object)
            {
                issues.Add("account_usage_summary_invalid");
            }
            else
            {
                summary = new OfficialAccountActivitySummary(
                    ReadNullableNonNegativeLong(
                        summaryElement,
                        "lifetimeTokens",
                        issues),
                    ReadNullableNonNegativeLong(
                        summaryElement,
                        "peakDailyTokens",
                        issues),
                    ReadNullableNonNegativeLong(
                        summaryElement,
                        "longestRunningTurnSec",
                        issues),
                    ReadNullableNonNegativeInt(
                        summaryElement,
                        "currentStreakDays",
                        issues),
                    ReadNullableNonNegativeInt(
                        summaryElement,
                        "longestStreakDays",
                        issues));
            }

            var buckets = new List<OfficialAccountDailyUsageBucket>();
            if (root.TryGetProperty("dailyUsageBuckets", out var dailyElement)
                && dailyElement.ValueKind is not (
                    JsonValueKind.Null or JsonValueKind.Undefined))
            {
                if (dailyElement.ValueKind != JsonValueKind.Array)
                {
                    issues.Add("daily_usage_buckets_invalid");
                }
                else
                {
                    foreach (var bucket in dailyElement.EnumerateArray())
                    {
                        if (!TryParseBucket(bucket, out var parsed))
                        {
                            issues.Add("daily_usage_bucket_invalid");
                            continue;
                        }

                        buckets.Add(parsed);
                    }
                }
            }

            if (summary is null && buckets.Count == 0)
            {
                return Degraded(
                    issues.FirstOrDefault() ?? "account_usage_absent",
                    fetchedAt,
                    cliVersion);
            }

            return new OfficialAccountActivitySnapshot(
                issues.Count == 0 ? "ready" : "partial",
                issues.FirstOrDefault(),
                summary,
                buckets.OrderBy(static bucket => bucket.StartDate).ToArray(),
                fetchedAt,
                cliVersion);
        }
        catch (JsonException)
        {
            return Degraded("invalid_json", fetchedAt, cliVersion);
        }
    }

    private static long? ReadNullableNonNegativeLong(
        JsonElement parent,
        string name,
        ICollection<string> issues)
    {
        if (!parent.TryGetProperty(name, out var element)
            || element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        if (element.ValueKind == JsonValueKind.Number
            && element.TryGetInt64(out var value)
            && value >= 0)
        {
            return value;
        }

        issues.Add("invalid_" + ToSnakeCase(name));
        return null;
    }

    private static int? ReadNullableNonNegativeInt(
        JsonElement parent,
        string name,
        ICollection<string> issues)
    {
        var issueCount = issues.Count;
        var value = ReadNullableNonNegativeLong(parent, name, issues);
        if (value is null)
        {
            return null;
        }

        if (value <= int.MaxValue)
        {
            return (int)value.Value;
        }

        if (issues.Count == issueCount)
        {
            issues.Add("invalid_" + ToSnakeCase(name));
        }

        return null;
    }

    private static bool TryParseBucket(
        JsonElement element,
        out OfficialAccountDailyUsageBucket bucket)
    {
        bucket = default!;
        if (element.ValueKind != JsonValueKind.Object
            || !element.TryGetProperty("startDate", out var dateElement)
            || dateElement.ValueKind != JsonValueKind.String
            || !DateOnly.TryParseExact(
                dateElement.GetString(),
                "yyyy-MM-dd",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var startDate)
            || !element.TryGetProperty("tokens", out var tokensElement)
            || tokensElement.ValueKind != JsonValueKind.Number
            || !tokensElement.TryGetInt64(out var tokens)
            || tokens < 0)
        {
            return false;
        }

        bucket = new OfficialAccountDailyUsageBucket(startDate, tokens);
        return true;
    }

    private static string ToSnakeCase(string value)
    {
        var result = new StringBuilder(value.Length + 4);
        foreach (var character in value)
        {
            if (char.IsUpper(character))
            {
                result.Append('_');
                result.Append(char.ToLowerInvariant(character));
            }
            else
            {
                result.Append(character);
            }
        }

        return result.ToString();
    }

    private static OfficialAccountActivitySnapshot Degraded(
        string failureCode,
        DateTimeOffset fetchedAt,
        string? cliVersion)
    {
        return new OfficialAccountActivitySnapshot(
            "degraded",
            failureCode,
            null,
            Array.Empty<OfficialAccountDailyUsageBucket>(),
            fetchedAt,
            cliVersion)
        {
            Provenance = ProvenanceGrade.StaleOrUnknown
        };
    }
}
