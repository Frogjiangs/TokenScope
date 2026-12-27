using System.Globalization;
using System.Text;
using TokenScope.Core.Domain;
using TokenScope.Core.Storage;

namespace TokenScope.Core.Analytics;

public sealed class UsageReportService
{
    private readonly TelemetryRepository _repository;

    public UsageReportService(TelemetryRepository repository)
    {
        _repository = repository;
    }

    public Task<UsageReportSnapshot> GetSnapshotAsync(
        UsageReportQuery query,
        CancellationToken cancellationToken = default)
    {
        return _repository.GetUsageReportAsync(query, cancellationToken);
    }

    public static string ToCsv(UsageReportSnapshot report)
    {
        var builder = new StringBuilder(
            Math.Max(1024, report.Rows.Count * 256));
        builder.AppendLine(
            "period_start,period_end,dimension_key,dimension_label,"
            + "input_tokens,cached_input_tokens,cache_write_input_tokens,"
            + "output_tokens,reasoning_output_tokens,total_tokens,"
            + "sample_count,task_count,technical_task_count,"
            + "auxiliary_session_count,coverage,credit_amount,credit_currency,"
            + "credit_source,credit_priced_tokens,credit_unpriced_tokens,"
            + "credit_coverage_percent,cost_provenance,token_provenance");
        foreach (var row in report.Rows)
        {
            AppendCsv(builder, row.PeriodStart.ToUniversalTime().ToString("O"));
            AppendCsv(builder, row.PeriodEnd.ToUniversalTime().ToString("O"));
            AppendCsv(builder, row.DimensionKey);
            AppendCsv(builder, row.DimensionLabel);
            AppendCsv(builder, row.InputTokens);
            AppendCsv(builder, row.CachedInputTokens);
            AppendCsv(builder, row.CacheWriteInputTokens);
            AppendCsv(builder, row.OutputTokens);
            AppendCsv(builder, row.ReasoningOutputTokens);
            AppendCsv(builder, row.TotalTokens);
            AppendCsv(builder, row.SampleCount);
            AppendCsv(builder, row.SessionCount);
            AppendCsv(builder, row.TechnicalTaskCount);
            AppendCsv(builder, row.AuxiliarySessionCount);
            AppendCsv(builder, row.Coverage);
            AppendCsv(
                builder,
                row.CostAmount?.ToString(
                    CultureInfo.InvariantCulture));
            AppendCsv(builder, row.CostCurrency);
            AppendCsv(builder, row.CostSource);
            AppendCsv(builder, row.CreditPricedTokens);
            AppendCsv(builder, row.CreditUnpricedTokens);
            AppendCsv(builder, row.CreditCoveragePercent);
            AppendCsv(builder, row.CostProvenance.ToString());
            AppendCsv(builder, row.Provenance.ToString(), final: true);
        }

        return builder.ToString();
    }

    private static void AppendCsv(
        StringBuilder builder,
        object? value,
        bool final = false)
    {
        var text = Convert.ToString(value, CultureInfo.InvariantCulture)
            ?? string.Empty;
        if (text.IndexOfAny([',', '"', '\r', '\n']) >= 0)
        {
            builder.Append('"');
            builder.Append(text.Replace("\"", "\"\"", StringComparison.Ordinal));
            builder.Append('"');
        }
        else
        {
            builder.Append(text);
        }

        builder.Append(final ? '\n' : ',');
    }
}
