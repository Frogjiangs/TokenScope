using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using TokenScope.Core.Domain;

namespace TokenScope.Core.Parsing;

public enum CodexRateLimitLineKind
{
    NotTokenCount,
    Malformed,
    InvalidTimestamp,
    RateLimitsAbsent,
    RateLimitsNull,
    RateLimitsNotObject,
    Observation
}

public readonly record struct CodexRateLimitLineResult(
    CodexRateLimitLineKind Kind,
    CodexRateLimitObservation? Observation);

/// <summary>Identity of the rollout file a line comes from (from its first session_meta and file name).</summary>
public sealed record CodexRolloutContext
{
    /// <summary>The path the file has (or had) as plain JSONL: .zst stripped.</summary>
    public required string LogicalJsonlPath { get; init; }

    public required string ThreadId { get; init; }

    public string? PageId { get; init; }

    public string? ForkedFromThreadId { get; init; }

    public long? ForkedFromOrdinalExclusive { get; init; }

    public long? ScanFileId { get; init; }

    /// <summary>Warning codes of a degraded identity (e.g. thread id taken from the file name).</summary>
    public string? IdentityWarning { get; init; }
}

/// <summary>What a first session_meta line proves about its file; the account id is hashed on read.</summary>
public sealed record CodexRolloutSessionMeta(
    string? ThreadId,
    string? ForkedFromThreadId,
    long? ForkedFromOrdinalExclusive,
    string? CreatorAccountScopeHash,
    DateTimeOffset? Timestamp);

/// <summary>Observations of one app-server rate-limit read plus the account evidence it carried.</summary>
public sealed record CodexAppServerRateLimitReading(
    IReadOnlyList<CodexRateLimitObservation> Observations,
    IReadOnlyList<CodexRateLimitAccountLink> AccountLinks);

/// <summary>
/// Turns official Codex rate-limit readings into rows of contract v0.2 without
/// interpreting them. It is independent of <see cref="CodexEventParser"/>: the
/// token parser keeps its account-quota semantics, while this extractor keeps
/// every limit id, the exact credit balance text, every unknown key, and the
/// native event identity (thread, page, ordinal).
/// </summary>
public static class CodexRateLimitObservationExtractor
{
    public const string SourceKeyDomain = "tokenscope.codex-rate-limit.source.v2";
    public const string EquivalenceKeyDomain = "tokenscope.codex-rate-limit.equivalence.v2";
    public const string LinkKeyDomain = "tokenscope.codex-rate-limit.account-link.v2";
    public const string Provider = "openai";
    public const string RolloutSourceClass = "codex_rollout.token_count";
    public const string AppServerSourceClass = "codex_app_server.rate_limits";
    public const long BalanceScale = 10_000_000_000L;

    private static readonly JsonWriterOptions CanonicalWriterOptions = new()
    {
        Indented = false,
        Encoder = JavaScriptEncoder.Default,
        SkipValidation = false
    };

    private sealed record Dialect(
        string LimitId,
        string LimitName,
        string PlanType,
        string Primary,
        string Secondary,
        string Credits,
        string IndividualLimit,
        string RateLimitReachedType,
        string SpendControlReached,
        string UsedPercent,
        string WindowMinutes,
        string ResetsAt,
        string Balance,
        string HasCredits,
        string Unlimited)
    {
        public HashSet<string> TopLevel { get; } = new(
            [LimitId, LimitName, PlanType, Primary, Secondary, Credits, IndividualLimit, RateLimitReachedType, SpendControlReached],
            StringComparer.Ordinal);

        public HashSet<string> Window { get; } = new([UsedPercent, WindowMinutes, ResetsAt], StringComparer.Ordinal);

        public HashSet<string> CreditKeys { get; } = new([Balance, HasCredits, Unlimited], StringComparer.Ordinal);
    }

    // Rollout JSONL (snake_case); the key set is constant over 230,467 events.
    private static readonly Dialect Jsonl = new(
        "limit_id", "limit_name", "plan_type", "primary", "secondary", "credits",
        "individual_limit", "rate_limit_reached_type", "spend_control_reached",
        "used_percent", "window_minutes", "resets_at",
        "balance", "has_credits", "unlimited");

    // app-server v2 RateLimitSnapshot (camelCase), `codex app-server generate-json-schema` 0.177.3.
    private static readonly Dialect AppServer = new(
        "limitId", "limitName", "planType", "primary", "secondary", "credits",
        "individualLimit", "rateLimitReachedType", "spendControlReached",
        "usedPercent", "windowDurationMins", "resetsAt",
        "balance", "hasCredits", "unlimited");

    public static bool MightContainTokenCount(string line) =>
        line.Contains("\"token_count\"", StringComparison.Ordinal);

    public static bool MightBeSessionMeta(string line) =>
        line.Contains("\"session_meta\"", StringComparison.Ordinal);

    /// <summary>
    /// Reads the identity facts of a session_meta line. The creator account id is
    /// hashed immediately (contract §4) and never returned or stored raw.
    /// </summary>
    public static CodexRolloutSessionMeta? TryReadSessionMeta(string line)
    {
        if (!MightBeSessionMeta(line))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !IsString(root, "type", "session_meta")
                || !root.TryGetProperty("payload", out var payload)
                || payload.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            DateTimeOffset? timestamp = null;
            if (root.TryGetProperty("timestamp", out var ts)
                && ts.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(
                    ts.GetString(),
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out var parsed))
            {
                timestamp = parsed;
            }

            long? forkedOrdinal = payload.TryGetProperty("forked_from_ordinal_exclusive", out var fo)
                                  && fo.ValueKind == JsonValueKind.Number
                                  && fo.TryGetInt64(out var forkedValue)
                ? forkedValue
                : null;
            var creatorHash = ReadPlainString(payload, "creator_account_id") is { Length: > 0 } creator ? AccountScopeHash(creator) : null;
            return new CodexRolloutSessionMeta(
                ReadPlainString(payload, "id"),
                ReadPlainString(payload, "forked_from_id"),
                forkedOrdinal,
                creatorHash,
                timestamp);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Extracts the reading of one rollout line. Lines that are not
    /// <c>event_msg/token_count</c>, or whose <c>rate_limits</c> is absent or
    /// null, produce no observation.
    /// </summary>
    public static CodexRateLimitLineResult ExtractFromRolloutLine(
        CodexRolloutContext context,
        string line,
        long? lineNumber,
        long? lineOffset,
        DateTimeOffset ingestedAt)
    {
        if (!MightContainTokenCount(line))
        {
            return new(CodexRateLimitLineKind.NotTokenCount, null);
        }

        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !IsString(root, "type", "event_msg")
                || !root.TryGetProperty("payload", out var payload)
                || payload.ValueKind != JsonValueKind.Object
                || !IsString(payload, "type", "token_count"))
            {
                return new(CodexRateLimitLineKind.NotTokenCount, null);
            }

            if (!payload.TryGetProperty("rate_limits", out var rateLimits))
            {
                return new(CodexRateLimitLineKind.RateLimitsAbsent, null);
            }

            if (rateLimits.ValueKind == JsonValueKind.Null)
            {
                return new(CodexRateLimitLineKind.RateLimitsNull, null);
            }

            if (rateLimits.ValueKind != JsonValueKind.Object)
            {
                return new(CodexRateLimitLineKind.RateLimitsNotObject, null);
            }

            if (!root.TryGetProperty("timestamp", out var timestampElement)
                || timestampElement.ValueKind != JsonValueKind.String)
            {
                return new(CodexRateLimitLineKind.InvalidTimestamp, null);
            }

            var rawTimestamp = timestampElement.GetString()!;
            if (!DateTimeOffset.TryParse(
                    rawTimestamp,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out var observedAt))
            {
                return new(CodexRateLimitLineKind.InvalidTimestamp, null);
            }

            var warnings = new List<string>();
            if (context.IdentityWarning is not null)
            {
                warnings.Add(context.IdentityWarning);
            }

            long? ordinal = null;
            if (root.TryGetProperty("ordinal", out var ordinalElement))
            {
                if (ordinalElement.ValueKind == JsonValueKind.Number && ordinalElement.TryGetInt64(out var value))
                {
                    ordinal = value;
                }
                else
                {
                    warnings.Add("ordinal_invalid");
                }
            }
            else
            {
                warnings.Add("ordinal_missing");
            }

            // A fork child's copied prefix (ordinal < forked_from_ordinal_exclusive)
            // is the parent's event: key it on the origin thread so the copy and
            // the original are one source event (the parent's page is unknown here).
            var copied = context.ForkedFromThreadId is not null
                         && context.ForkedFromOrdinalExclusive is { } exclusive
                         && ordinal is { } position
                         && position < exclusive;
            var originThread = copied ? context.ForkedFromThreadId! : context.ThreadId;
            var payloadSha = PayloadSha256(observedAt, rateLimits);
            var nativeIdentity = originThread + "\0" + (copied ? string.Empty : context.PageId ?? string.Empty) + "\0"
                                 + (ordinal is { } n
                                     ? "ordinal:" + n.ToString(CultureInfo.InvariantCulture)
                                     : "offset:" + (lineOffset ?? -1).ToString(CultureInfo.InvariantCulture));
            var observation = Build(
                rateLimits,
                Jsonl,
                CodexRateLimitObservationSources.CodexJsonl,
                SourceEventKey(RolloutSourceClass, nativeIdentity, payloadSha),
                rawTimestamp,
                observedAt,
                fetchedAt: null,
                ingestedAt,
                limitIdFallback: null,
                warnings) with
            {
                ThreadId = context.ThreadId,
                PageId = context.PageId,
                OriginThreadId = originThread,
                EventOrdinal = ordinal,
                LineNumber = lineNumber,
                LineOffset = lineOffset,
                FirstEventKey = EventKeyFactory.Create(context.LogicalJsonlPath, line),
                FirstScanFileId = context.ScanFileId
            };
            return new(CodexRateLimitLineKind.Observation, observation);
        }
        catch (JsonException)
        {
            return new(CodexRateLimitLineKind.Malformed, null);
        }
    }

    /// <summary>
    /// Extracts every snapshot of an app-server <c>account/rateLimits/read</c>
    /// result (each <c>rateLimitsByLimitId</c> entry and the single-bucket
    /// <c>rateLimits</c> view) as items of one collection batch, plus the
    /// hashed top-level <c>accountId</c> as observation-scoped account evidence.
    /// No other top-level field is read.
    /// </summary>
    public static CodexAppServerRateLimitReading ExtractFromAppServerResult(
        string resultJson,
        DateTimeOffset fetchedAt,
        DateTimeOffset ingestedAt)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(resultJson);
        }
        catch (JsonException)
        {
            return new(Array.Empty<CodexRateLimitObservation>(), Array.Empty<CodexRateLimitAccountLink>());
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return new(Array.Empty<CodexRateLimitObservation>(), Array.Empty<CodexRateLimitAccountLink>());
            }

            var rawTimestamp = FormatUtcMilliseconds(fetchedAt);
            var observedAt = ParseUtcMilliseconds(rawTimestamp);
            var batch = "batch:" + observedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
            var observations = new List<CodexRateLimitObservation>();
            var payloads = new HashSet<string>(StringComparer.Ordinal);

            void Add(JsonElement snapshot, string item, string? limitIdFallback)
            {
                var payloadSha = PayloadSha256(observedAt, snapshot);
                if (!payloads.Add(payloadSha) && item == "rateLimits")
                {
                    // The single-bucket view repeats one by-id snapshot verbatim:
                    // the same reading of the same batch, stored once.
                    return;
                }

                observations.Add(Build(
                    snapshot,
                    AppServer,
                    CodexRateLimitObservationSources.CodexAppServer,
                    SourceEventKey(AppServerSourceClass, batch + "\0" + item, payloadSha),
                    rawTimestamp,
                    observedAt,
                    observedAt,
                    ingestedAt,
                    limitIdFallback,
                    new List<string>()) with
                {
                    CollectionItem = item
                });
            }

            if (root.TryGetProperty("rateLimitsByLimitId", out var byLimitId)
                && byLimitId.ValueKind == JsonValueKind.Object)
            {
                foreach (var entry in byLimitId.EnumerateObject())
                {
                    if (entry.Value.ValueKind == JsonValueKind.Object)
                    {
                        Add(entry.Value, "rateLimitsByLimitId." + entry.Name, entry.Name);
                    }
                }
            }

            if (root.TryGetProperty("rateLimits", out var single)
                && single.ValueKind == JsonValueKind.Object)
            {
                Add(single, "rateLimits", null);
            }

            var links = new List<CodexRateLimitAccountLink>();
            var accountId = ReadPlainString(root, "accountId");
            if (!string.IsNullOrWhiteSpace(accountId))
            {
                var hash = AccountScopeHash(accountId);
                foreach (var observation in observations)
                {
                    links.Add(CreateAccountLink(
                        CodexRateLimitAccountEvidence.ScopeObservation,
                        observation.SourceEventKey,
                        effectiveFromOrdinal: null,
                        hash,
                        CodexRateLimitAccountEvidence.AppServerAccountHash,
                        evidenceRef: batch,
                        evidenceObservedAt: observedAt,
                        recordedAt: ingestedAt));
                }
            }

            return new(observations, links);
        }
    }

    /// <summary>sha256(lower(GUID 'D' form))[:10] — the Claude contract's truncated account hash.</summary>
    public static string AccountScopeHash(string accountId)
    {
        var normalized = Guid.TryParse(accountId.Trim(), out var guid)
            ? guid.ToString("D")
            : accountId.Trim().ToLowerInvariant();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))
            .ToLowerInvariant()[..10];
    }

    public static CodexRateLimitAccountLink CreateAccountLink(
        string scopeKind,
        string scopeRef,
        long? effectiveFromOrdinal,
        string accountScopeHash,
        string evidenceType,
        string? evidenceRef,
        DateTimeOffset? evidenceObservedAt,
        DateTimeOffset recordedAt,
        string relation = CodexRateLimitAccountEvidence.Asserts,
        string? revokesLinkKey = null)
    {
        var key = Hash32(
            LinkKeyDomain,
            scopeKind,
            scopeRef,
            effectiveFromOrdinal?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            accountScopeHash,
            evidenceType,
            relation,
            revokesLinkKey ?? string.Empty);
        return new CodexRateLimitAccountLink
        {
            LinkKey = key,
            ScopeKind = scopeKind,
            ScopeRef = scopeRef,
            EffectiveFromOrdinal = effectiveFromOrdinal,
            AccountScopeHash = accountScopeHash,
            EvidenceType = evidenceType,
            EvidenceRef = evidenceRef,
            EvidenceObservedAt = evidenceObservedAt,
            Relation = relation,
            RevokesLinkKey = revokesLinkKey,
            RecordedAt = recordedAt
        };
    }

    /// <summary>
    /// Exact decimal text → balance × 10^10 using integer arithmetic only.
    /// Accepts <c>[+-]?digits[.digits]</c>; more than ten fractional digits are
    /// accepted only when the extra digits are zero. Never uses floating point.
    /// </summary>
    public static bool TryParseBalanceE10(string? text, out long valueE10)
    {
        valueE10 = 0;
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        var span = text.AsSpan();
        var index = 0;
        var negative = false;
        if (span[0] is '+' or '-')
        {
            negative = span[0] == '-';
            index = 1;
        }

        long integer = 0;
        var integerDigits = 0;
        while (index < span.Length && char.IsAsciiDigit(span[index]))
        {
            if (integer > (long.MaxValue - 9) / 10)
            {
                return false;
            }

            integer = integer * 10 + (span[index] - '0');
            integerDigits++;
            index++;
        }

        if (integerDigits == 0)
        {
            return false;
        }

        long fraction = 0;
        var fractionDigits = 0;
        if (index < span.Length && span[index] == '.')
        {
            index++;
            while (index < span.Length && char.IsAsciiDigit(span[index]))
            {
                if (fractionDigits < 10)
                {
                    fraction = fraction * 10 + (span[index] - '0');
                }
                else if (span[index] != '0')
                {
                    return false; // finer than 1e-10: not exactly representable
                }

                fractionDigits++;
                index++;
            }

            if (fractionDigits == 0)
            {
                return false;
            }
        }

        if (index != span.Length)
        {
            return false;
        }

        for (var scale = Math.Min(fractionDigits, 10); scale < 10; scale++)
        {
            fraction *= 10;
        }

        if (integer > (long.MaxValue - fraction) / BalanceScale)
        {
            return false;
        }

        var magnitude = integer * BalanceScale + fraction;
        valueE10 = negative ? -magnitude : magnitude;
        return true;
    }

    public static string FormatUtcMilliseconds(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    public static DateTimeOffset ParseUtcMilliseconds(string value) =>
        DateTimeOffset.ParseExact(
            value,
            "yyyy-MM-dd'T'HH:mm:ss.fff'Z'",
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

    /// <summary>Recursively key-sorted, whitespace-free JSON; numbers keep their raw text.</summary>
    public static string CanonicalJson(JsonElement element)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, CanonicalWriterOptions))
        {
            WriteCanonical(writer, element);
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, checked((int)buffer.Length));
    }

    private static void WriteCanonical(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject().OrderBy(static p => p.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(property.Name);
                    WriteCanonical(writer, property.Value);
                }

                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    WriteCanonical(writer, item);
                }

                writer.WriteEndArray();
                break;
            case JsonValueKind.String:
                writer.WriteStringValue(element.GetString());
                break;
            case JsonValueKind.Number:
                writer.WriteRawValue(element.GetRawText(), skipInputValidation: true);
                break;
            case JsonValueKind.True:
                writer.WriteBooleanValue(true);
                break;
            case JsonValueKind.False:
                writer.WriteBooleanValue(false);
                break;
            default:
                writer.WriteNullValue();
                break;
        }
    }

    private static string CanonicalTimestamp(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);

    private static string PayloadSha256(DateTimeOffset observedAt, JsonElement rateLimits) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            CanonicalTimestamp(observedAt) + "\0" + CanonicalJson(rateLimits))));

    private static string SourceEventKey(string sourceClass, string nativeIdentity, string payloadSha) =>
        Hash32(SourceKeyDomain, Provider, sourceClass, nativeIdentity, payloadSha);

    private static string Hash32(params string[] parts) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\0', parts))))[..32];

    private static string EquivalenceKey(CodexRateLimitObservation observation)
    {
        static string Number(double? value) => value?.ToString("R", CultureInfo.InvariantCulture) ?? "~";
        static string Integer(long? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "~";
        static string Flag(bool? value) => value is null ? "~" : value.Value ? "1" : "0";
        var balance = observation.CreditsBalanceE10?.ToString(CultureInfo.InvariantCulture)
                      ?? (observation.CreditsBalanceText is null ? "~" : "text:" + observation.CreditsBalanceText);
        return Hash32(
            EquivalenceKeyDomain,
            FormatUtcMilliseconds(observation.ObservedAt),
            observation.LimitId ?? "~",
            observation.PlanType ?? "~",
            Number(observation.PrimaryUsedPercent) + "/" + Integer(observation.PrimaryWindowMinutes) + "/" + Integer(observation.PrimaryResetsAtUnix),
            Number(observation.SecondaryUsedPercent) + "/" + Integer(observation.SecondaryWindowMinutes) + "/" + Integer(observation.SecondaryResetsAtUnix),
            balance,
            Flag(observation.CreditsHasCredits),
            Flag(observation.CreditsUnlimited),
            observation.RateLimitReachedType ?? "~",
            CanonicalOrMissing(observation.SpendControlReachedJson),
            CanonicalOrMissing(observation.IndividualLimitJson));
    }

    private static string CanonicalOrMissing(string? rawJson)
    {
        if (rawJson is null)
        {
            return "~";
        }

        using var document = JsonDocument.Parse(rawJson);
        return CanonicalJson(document.RootElement);
    }

    private static CodexRateLimitObservation Build(
        JsonElement rateLimits,
        Dialect dialect,
        string source,
        string sourceEventKey,
        string rawTimestamp,
        DateTimeOffset observedAt,
        DateTimeOffset? fetchedAt,
        DateTimeOffset ingestedAt,
        string? limitIdFallback,
        List<string> warnings)
    {
        var extra = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in rateLimits.EnumerateObject())
        {
            if (!dialect.TopLevel.Contains(property.Name))
            {
                extra[property.Name] = property.Value.GetRawText();
            }
        }

        var limitId = ReadString(rateLimits, dialect.LimitId, "limit_id", warnings, extra);
        if (limitId is null && limitIdFallback is not null)
        {
            limitId = limitIdFallback;
            warnings.Add("limit_id_from_map_key");
        }

        var primary = ReadWindow(rateLimits, dialect.Primary, "primary", dialect, warnings, extra);
        var secondary = ReadWindow(rateLimits, dialect.Secondary, "secondary", dialect, warnings, extra);
        var credits = ReadCredits(rateLimits, dialect, warnings, extra);
        var observation = new CodexRateLimitObservation
        {
            SourceEventKey = sourceEventKey,
            EquivalenceKey = string.Empty,
            Source = source,
            ObservedAt = observedAt,
            ObservedAtRaw = rawTimestamp,
            FetchedAt = fetchedAt,
            IngestedAt = ingestedAt,
            LimitId = limitId,
            LimitName = ReadString(rateLimits, dialect.LimitName, "limit_name", warnings, extra),
            PlanType = ReadString(rateLimits, dialect.PlanType, "plan_type", warnings, extra),
            PrimaryUsedPercent = primary.UsedPercent,
            PrimaryWindowMinutes = primary.WindowMinutes,
            PrimaryResetsAtUnix = primary.ResetsAt,
            SecondaryUsedPercent = secondary.UsedPercent,
            SecondaryWindowMinutes = secondary.WindowMinutes,
            SecondaryResetsAtUnix = secondary.ResetsAt,
            CreditsBalanceText = credits.BalanceText,
            CreditsBalanceE10 = credits.BalanceE10,
            CreditsHasCredits = credits.HasCredits,
            CreditsUnlimited = credits.Unlimited,
            RateLimitReachedType = ReadString(
                rateLimits,
                dialect.RateLimitReachedType,
                "rate_limit_reached_type",
                warnings,
                extra),
            SpendControlReachedJson = ReadRawUnlessNull(rateLimits, dialect.SpendControlReached),
            IndividualLimitJson = ReadRawUnlessNull(rateLimits, dialect.IndividualLimit),
            ExtraJson = extra.Count == 0 ? null : SerializeExtra(extra),
            ParseWarnings = warnings.Count == 0 ? null : string.Join(';', warnings.Distinct(StringComparer.Ordinal))
        };
        return observation with { EquivalenceKey = EquivalenceKey(observation) };
    }

    private readonly record struct WindowValues(double? UsedPercent, long? WindowMinutes, long? ResetsAt);

    private readonly record struct CreditValues(string? BalanceText, long? BalanceE10, bool? HasCredits, bool? Unlimited);

    private static WindowValues ReadWindow(
        JsonElement rateLimits,
        string name,
        string column,
        Dialect dialect,
        List<string> warnings,
        SortedDictionary<string, string> extra)
    {
        if (!rateLimits.TryGetProperty(name, out var window)
            || window.ValueKind == JsonValueKind.Null)
        {
            return default;
        }

        if (window.ValueKind != JsonValueKind.Object)
        {
            warnings.Add(column + "_not_object");
            extra[column] = window.GetRawText();
            return default;
        }

        foreach (var property in window.EnumerateObject())
        {
            if (!dialect.Window.Contains(property.Name))
            {
                extra[column + "." + property.Name] = property.Value.GetRawText();
            }
        }

        double? used = null;
        if (window.TryGetProperty(dialect.UsedPercent, out var usedElement)
            && usedElement.ValueKind != JsonValueKind.Null)
        {
            if (usedElement.ValueKind == JsonValueKind.Number
                && usedElement.TryGetDouble(out var usedValue)
                && double.IsFinite(usedValue))
            {
                used = usedValue;
                if (usedValue is < 0 or > 100)
                {
                    warnings.Add(column + "_used_percent_out_of_range");
                }
            }
            else
            {
                warnings.Add(column + "_used_percent_invalid");
                extra[column + "." + dialect.UsedPercent] = usedElement.GetRawText();
            }
        }

        return new WindowValues(
            used,
            ReadInteger(window, dialect.WindowMinutes, column + "_window_minutes", column, warnings, extra),
            ReadInteger(window, dialect.ResetsAt, column + "_resets_at", column, warnings, extra));
    }

    private static CreditValues ReadCredits(
        JsonElement rateLimits,
        Dialect dialect,
        List<string> warnings,
        SortedDictionary<string, string> extra)
    {
        if (!rateLimits.TryGetProperty(dialect.Credits, out var credits)
            || credits.ValueKind == JsonValueKind.Null)
        {
            return default;
        }

        if (credits.ValueKind != JsonValueKind.Object)
        {
            warnings.Add("credits_not_object");
            extra["credits"] = credits.GetRawText();
            return default;
        }

        foreach (var property in credits.EnumerateObject())
        {
            if (!dialect.CreditKeys.Contains(property.Name))
            {
                extra["credits." + property.Name] = property.Value.GetRawText();
            }
        }

        string? text = null;
        long? e10 = null;
        if (credits.TryGetProperty(dialect.Balance, out var balance)
            && balance.ValueKind != JsonValueKind.Null)
        {
            if (balance.ValueKind == JsonValueKind.String)
            {
                text = balance.GetString();
            }
            else if (balance.ValueKind == JsonValueKind.Number)
            {
                text = balance.GetRawText();
                warnings.Add("credits_balance_number");
            }
            else
            {
                warnings.Add("credits_balance_invalid");
                extra["credits." + dialect.Balance] = balance.GetRawText();
            }

            if (text is not null)
            {
                if (TryParseBalanceE10(text, out var parsed))
                {
                    e10 = parsed;
                }
                else
                {
                    warnings.Add("credits_balance_not_exact_e10");
                }
            }
        }

        return new CreditValues(
            text,
            e10,
            ReadBoolean(credits, dialect.HasCredits, "credits_has_credits", warnings, extra),
            ReadBoolean(credits, dialect.Unlimited, "credits_unlimited", warnings, extra));
    }

    private static string? ReadString(
        JsonElement element,
        string name,
        string column,
        List<string> warnings,
        SortedDictionary<string, string> extra)
    {
        if (!element.TryGetProperty(name, out var value)
            || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.String)
        {
            return value.GetString();
        }

        warnings.Add(column + "_not_string");
        extra[name] = value.GetRawText();
        return null;
    }

    private static string? ReadPlainString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static long? ReadInteger(
        JsonElement element,
        string name,
        string column,
        string prefix,
        List<string> warnings,
        SortedDictionary<string, string> extra)
    {
        if (!element.TryGetProperty(name, out var value)
            || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var integer))
        {
            return integer;
        }

        warnings.Add(column + "_invalid");
        extra[prefix + "." + name] = value.GetRawText();
        return null;
    }

    private static bool? ReadBoolean(
        JsonElement element,
        string name,
        string column,
        List<string> warnings,
        SortedDictionary<string, string> extra)
    {
        if (!element.TryGetProperty(name, out var value)
            || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return value.GetBoolean();
        }

        warnings.Add(column + "_invalid");
        extra["credits." + name] = value.GetRawText();
        return null;
    }

    private static string? ReadRawUnlessNull(JsonElement element, string name)
    {
        return element.TryGetProperty(name, out var value)
               && value.ValueKind != JsonValueKind.Null
            ? value.GetRawText()
            : null;
    }

    private static bool IsString(JsonElement element, string name, string expected)
    {
        return element.TryGetProperty(name, out var value)
               && value.ValueKind == JsonValueKind.String
               && string.Equals(value.GetString(), expected, StringComparison.Ordinal);
    }

    private static string SerializeExtra(SortedDictionary<string, string> extra)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, CanonicalWriterOptions))
        {
            writer.WriteStartObject();
            foreach (var (key, raw) in extra)
            {
                writer.WritePropertyName(key);
                writer.WriteRawValue(raw, skipInputValidation: false);
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, checked((int)buffer.Length));
    }
}
