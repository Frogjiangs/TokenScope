using System.Globalization;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Accounting;

namespace TokenScope.Core.Storage;

public sealed partial class TelemetryRepository
{
    // Card prices have at most three fractional digits per million tokens.
    // Sum integer nanocredits so SQL grouping does not change the amount.
    private const decimal CreditScale = 1_000_000_000m;

    private static CodexQuote ReportQuote(string? model, string? tier, string observed)
    {
        var at = DateTimeOffset.Parse(observed, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
        // Older single-rate records predate tier evidence. Preserve the published
        // base price only where no other paid rate exists for that card.
        if (string.IsNullOrEmpty(tier)
            && CodexCreditRateCard.Metadata.EvaluateCoverage(model, at) == RateCardCoverageState.Verified
            && CodexRateLedger.Quote(model, at, "pro", "priority").PaidMultiplier is null
            && CodexRateLedger.Quote(model, at, "pro", "ultrafast").PaidMultiplier is null)
            tier = "standard";
        return CodexRateLedger.Quote(model, at, "pro", tier);
    }

    private static void RegisterCreditRateFunctions(SqliteConnection connection)
    {
        // Personal paid-credit equivalent, not a claim about the subscription
        // debit. Output already includes reasoning; input already includes cache.
        connection.CreateFunction<string?, string?, string, long, long, long, long?>(
            "tokenscope_credit_estimate", (model, tier, at, input, cached, output) =>
            {
                var quote = ReportQuote(model, tier, at);
                var amount = quote.Standard(input, cached, output) * quote.PaidMultiplier;
                return amount is null ? null : decimal.ToInt64(amount.Value * CreditScale);
            }, isDeterministic: true);
        connection.CreateFunction<string?, string?, string, string>(
            "tokenscope_credit_version", (model, tier, at) => ReportQuote(model, tier, at).Version,
            isDeterministic: true);
    }
}
