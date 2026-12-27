using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TokenScope.Core.Domain;
using TokenScope.Core.OpenTelemetry;
using TokenScope.Core.Parsing;

namespace TokenScope.Core.Collectors;

public sealed record CodexQuotaFetchResult(
    string State,
    string? FailureCode,
    IReadOnlyList<QuotaWindow> Windows,
    DateTimeOffset FetchedAt,
    string? CliVersion)
{
    public string? AccountScopeHash { get; init; }

    public string? AccountScopeProvenance { get; init; }

    public string? AccountScopeFailureCode { get; init; }

    /// <summary>Every rate-limit snapshot of the response (all limit ids, credits), for codex_rate_limit_observations.</summary>
    public IReadOnlyList<CodexRateLimitObservation> RateLimitObservations { get; init; } =
        Array.Empty<CodexRateLimitObservation>();

    /// <summary>Hashed account evidence of the response (never the raw id).</summary>
    public IReadOnlyList<CodexRateLimitAccountLink> RateLimitAccountLinks { get; init; } =
        Array.Empty<CodexRateLimitAccountLink>();
}

internal sealed record CodexAccountScopeParseResult(
    string? AccountScopeHash,
    string? AccountScopeProvenance,
    string? FailureCode);

public sealed record CodexAppServerQuotaClientOptions
{
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(12);

    public int MaximumResponseLineCharacters { get; init; } = 1024 * 1024;
}

/// <summary>
/// Reads the supported Codex app-server v2 rate-limit snapshot over a short-lived
/// JSONL stdio connection. It never reads browser state, cookies, or auth files.
/// Every failure is returned as a bounded code so local JSONL token collection
/// can continue independently.
/// </summary>
public sealed class CodexAppServerQuotaClient
{
    public const int ProtocolVersion = CodexAppServerProtocolContract.ProtocolVersion;
    public const string AccountScopeProvenanceAccountReadEmailV1 =
        "account_read_email_v1";
    private const string CanonicalAccountRateLimitId = "codex";

    private readonly CodexAppServerOneShotClient _rpc;

    public CodexAppServerQuotaClient(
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

    public async Task<CodexQuotaFetchResult> FetchAsync(
        CancellationToken cancellationToken = default)
    {
        var responses = await _rpc.ExecuteBatchAsync(
            [
                new CodexAppServerRpcRequest(
                    "account/rateLimits/read",
                    "tokenscope-quota-read",
                    "rate_limits"),
                new CodexAppServerRpcRequest(
                    "account/read",
                    "tokenscope-account-read",
                    "account_read",
                    new { refreshToken = false })
            ],
            cancellationToken);

        var quotaResponse = responses[0];
        var accountResponse = responses[1];
        var accountScope = accountResponse.FailureCode is null
            ? ParseAccountScopeResult(accountResponse.ResultJson!)
            : AccountScopeFailed(accountResponse.FailureCode);

        if (quotaResponse.FailureCode is not null)
        {
            return WithAccountScope(
                Degraded(
                    quotaResponse.FailureCode,
                    quotaResponse.FetchedAt,
                    quotaResponse.CliVersion),
                accountScope);
        }

        var reading = CodexRateLimitObservationExtractor.ExtractFromAppServerResult(
            quotaResponse.ResultJson!,
            quotaResponse.FetchedAt,
            DateTimeOffset.UtcNow);
        return WithAccountScope(
            ParseRateLimitsResult(
                quotaResponse.ResultJson!,
                quotaResponse.FetchedAt,
                quotaResponse.CliVersion),
            accountScope) with
        {
            RateLimitObservations = reading.Observations,
            RateLimitAccountLinks = reading.AccountLinks
        };
    }

    internal static CodexAccountScopeParseResult ParseAccountScopeResult(
        string resultJson)
    {
        try
        {
            using var document = JsonDocument.Parse(resultJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return AccountScopeFailed("account_read_missing");
            }

            if (!root.TryGetProperty("account", out var account)
                || account.ValueKind is JsonValueKind.Null
                    or JsonValueKind.Undefined)
            {
                return AccountScopeFailed("account_read_account_missing");
            }

            if (account.ValueKind != JsonValueKind.Object)
            {
                return AccountScopeFailed("account_read_account_invalid");
            }

            if (!account.TryGetProperty("type", out var typeElement)
                || typeElement.ValueKind is JsonValueKind.Null
                    or JsonValueKind.Undefined)
            {
                return AccountScopeFailed("account_read_type_missing");
            }

            if (typeElement.ValueKind != JsonValueKind.String)
            {
                return AccountScopeFailed("account_read_type_invalid");
            }

            var accountType = typeElement.GetString()?.Trim();
            if (!string.Equals(
                    accountType,
                    "chatgpt",
                    StringComparison.OrdinalIgnoreCase))
            {
                return AccountScopeFailed("account_read_type_unsupported");
            }

            if (!account.TryGetProperty("email", out var emailElement)
                || emailElement.ValueKind is JsonValueKind.Null
                    or JsonValueKind.Undefined)
            {
                return AccountScopeFailed("account_read_email_missing");
            }

            if (emailElement.ValueKind != JsonValueKind.String)
            {
                return AccountScopeFailed("account_read_email_invalid");
            }

            var normalizedEmail = emailElement.GetString()?
                .Trim()
                .Normalize(NormalizationForm.FormC)
                .ToLowerInvariant()
                .Normalize(NormalizationForm.FormC);
            if (string.IsNullOrWhiteSpace(normalizedEmail)
                || normalizedEmail.Length > 320
                || !normalizedEmail.Contains('@', StringComparison.Ordinal))
            {
                return AccountScopeFailed("account_read_email_invalid");
            }

            var scopeMaterial =
                AccountScopeProvenanceAccountReadEmailV1
                + "\0chatgpt\0"
                + normalizedEmail;
            var scopeHash = Convert.ToHexString(
                    SHA256.HashData(Encoding.UTF8.GetBytes(scopeMaterial)))
                .ToLowerInvariant();
            return new CodexAccountScopeParseResult(
                scopeHash,
                AccountScopeProvenanceAccountReadEmailV1,
                null);
        }
        catch (JsonException)
        {
            return AccountScopeFailed("account_read_invalid_json");
        }
    }

    public static CodexQuotaFetchResult ParseRateLimitsResult(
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
                return Degraded("rate_limits_missing", fetchedAt, cliVersion);
            }

            if (!TrySelectCanonicalRateLimits(
                    root,
                    out var rateLimits,
                    out var selectionFailure))
            {
                return Degraded(selectionFailure, fetchedAt, cliVersion);
            }

            var issues = new List<string>();
            string? planType = null;
            if (rateLimits.TryGetProperty("planType", out var planElement)
                && planElement.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
            {
                if (planElement.ValueKind == JsonValueKind.String)
                {
                    planType = planElement.GetString();
                }
                else
                {
                    issues.Add("invalid_plan_type");
                }
            }

            var windows = new List<QuotaWindow>(2);
            ParseWindow(rateLimits, "primary", planType, fetchedAt, windows, issues);
            ParseWindow(rateLimits, "secondary", planType, fetchedAt, windows, issues);
            if (windows.Count == 0)
            {
                return Degraded(
                    issues.FirstOrDefault() ?? "quota_windows_absent",
                    fetchedAt,
                    cliVersion);
            }

            return new CodexQuotaFetchResult(
                issues.Count == 0 ? "ready" : "partial",
                issues.FirstOrDefault(),
                windows,
                fetchedAt,
                cliVersion);
        }
        catch (JsonException)
        {
            return Degraded("invalid_json", fetchedAt, cliVersion);
        }
    }

    private static bool TrySelectCanonicalRateLimits(
        JsonElement root,
        out JsonElement rateLimits,
        out string failureCode)
    {
        rateLimits = default;
        failureCode = "rate_limits_missing";

        if (root.TryGetProperty("rateLimitsByLimitId", out var byLimitId)
            && byLimitId.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
        {
            if (byLimitId.ValueKind != JsonValueKind.Object)
            {
                failureCode = "rate_limits_by_id_invalid";
                return false;
            }

            foreach (var limit in byLimitId.EnumerateObject())
            {
                if (!string.Equals(
                        limit.Name,
                        CanonicalAccountRateLimitId,
                        StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (limit.Value.ValueKind != JsonValueKind.Object)
                {
                    failureCode = "canonical_rate_limits_invalid";
                    return false;
                }

                rateLimits = limit.Value;
                failureCode = string.Empty;
                return true;
            }

            // When the server exposes identities, the unkeyed default may be
            // whichever model is active. Never reinterpret it as the account
            // quota if the canonical account identity is absent.
            failureCode = "canonical_rate_limits_missing";
            return false;
        }

        if (!root.TryGetProperty("rateLimits", out rateLimits)
            || rateLimits.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        failureCode = string.Empty;
        return true;
    }

    private static void ParseWindow(
        JsonElement rateLimits,
        string windowName,
        string? planType,
        DateTimeOffset fetchedAt,
        ICollection<QuotaWindow> windows,
        ICollection<string> issues)
    {
        if (!rateLimits.TryGetProperty(windowName, out var window)
            || window.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return;
        }

        if (window.ValueKind != JsonValueKind.Object
            || !window.TryGetProperty("usedPercent", out var usedElement)
            || usedElement.ValueKind != JsonValueKind.Number
            || !usedElement.TryGetDouble(out var usedPercent)
            || double.IsNaN(usedPercent)
            || double.IsInfinity(usedPercent)
            || usedPercent < 0
            || usedPercent > 100)
        {
            issues.Add("invalid_" + windowName + "_used_percent");
            return;
        }

        int? windowMinutes = null;
        if (window.TryGetProperty("windowDurationMins", out var minutesElement)
            && minutesElement.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
        {
            if (minutesElement.ValueKind == JsonValueKind.Number
                && minutesElement.TryGetInt64(out var minutes)
                && minutes is >= 0 and <= int.MaxValue)
            {
                windowMinutes = (int)minutes;
            }
            else
            {
                issues.Add("invalid_" + windowName + "_window_minutes");
            }
        }

        DateTimeOffset? resetsAt = null;
        if (window.TryGetProperty("resetsAt", out var resetElement)
            && resetElement.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
        {
            if (resetElement.ValueKind == JsonValueKind.Number
                && resetElement.TryGetInt64(out var resetSeconds))
            {
                try
                {
                    resetsAt = DateTimeOffset.FromUnixTimeSeconds(resetSeconds);
                }
                catch (ArgumentOutOfRangeException)
                {
                    issues.Add("invalid_" + windowName + "_reset");
                }
            }
            else
            {
                issues.Add("invalid_" + windowName + "_reset");
            }
        }

        windows.Add(
            new QuotaWindow(
                windowName,
                usedPercent,
                windowMinutes,
                resetsAt,
                planType,
                ProvenanceGrade.OfficialLive)
            {
                Source = QuotaSources.CodexAppServerV2,
                FetchedAt = fetchedAt
            });
    }

    private static CodexQuotaFetchResult Degraded(
        string failureCode,
        DateTimeOffset fetchedAt,
        string? cliVersion)
    {
        return new CodexQuotaFetchResult(
            "degraded",
            failureCode,
            Array.Empty<QuotaWindow>(),
            fetchedAt,
            cliVersion);
    }

    private static CodexQuotaFetchResult WithAccountScope(
        CodexQuotaFetchResult result,
        CodexAccountScopeParseResult accountScope)
    {
        return result with
        {
            AccountScopeHash = accountScope.AccountScopeHash,
            AccountScopeProvenance = accountScope.AccountScopeProvenance,
            AccountScopeFailureCode = accountScope.FailureCode
        };
    }

    private static CodexAccountScopeParseResult AccountScopeFailed(
        string failureCode)
    {
        return new CodexAccountScopeParseResult(null, null, failureCode);
    }

}
