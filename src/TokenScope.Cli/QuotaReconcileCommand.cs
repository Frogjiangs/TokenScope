using System.Text.Json;
using TokenScope.Core.Configuration;
using TokenScope.Core.Storage;

internal sealed record QuotaReconcileCommandResult(bool Handled, int ExitCode);

internal static class QuotaReconcileCommand
{
    private const int ValidationExitCode = 2;
    private const int BlockedExitCode = 3;
    private const int OperationalFailureExitCode = 5;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static async Task<QuotaReconcileCommandResult> TryRunAsync(
        string[] arguments,
        TextWriter output,
        TextWriter error,
        CancellationToken cancellationToken = default)
    {
        if (arguments.Length == 0
            || !string.Equals(
                arguments[0],
                "quota-reconcile",
                StringComparison.OrdinalIgnoreCase))
        {
            return new QuotaReconcileCommandResult(false, 0);
        }

        QuotaReconcileOptions options;
        try
        {
            options = Parse(arguments);
            if (options.Phase == "apply")
                FixtureSources.ValidateDataDirectory(Path.GetDirectoryName(options.SourceDatabase), fixture: null);
        }
        catch (Exception exception) when (
            exception is ArgumentException
                or NotSupportedException
                or PathTooLongException
                or InvalidDataException
                or JsonException)
        {
            await WriteAsync(
                error,
                new
                {
                    eventName = "quota_reconcile_error",
                    exitCode = ValidationExitCode,
                    errorCode = "invalid_arguments",
                    message = exception.Message
                });
            return new QuotaReconcileCommandResult(true, ValidationExitCode);
        }

        try
        {
            if (options.Phase == "plan")
            {
                var plan = await TelemetryRepository
                    .PlanQuotaAdmissionReconciliationV12Async(
                        options.SourceDatabase,
                        cancellationToken);
                await WriteAsync(
                    output,
                    new
                    {
                        eventName = "quota_reconcile_plan",
                        status = plan.ActionCount == 0
                            ? plan.Holds.Count == 0
                                ? "converged"
                                : "converged_with_hold"
                            : "planned",
                        sourceDatabase = options.SourceDatabase,
                        plan
                    });
                return new QuotaReconcileCommandResult(true, 0);
            }

            var preview = await TelemetryRepository
                .PlanQuotaAdmissionReconciliationV12Async(
                    options.SourceDatabase,
                    cancellationToken);
            QuotaAdmissionReconciliationApplyResultV12 result;
            if (preview.ActionCount == 0 && preview.Resets.Count == 0)
            {
                result = await TelemetryRepository
                    .ApplyQuotaAdmissionReconciliationV12Async(
                        options.SourceDatabase,
                        options.ExpectedPlanSha256!,
                        cancellationToken);
            }
            else
            {
                using var writerLease = DatabaseProcessLease.AcquireWriter(
                    options.SourceDatabase);
                result = await TelemetryRepository
                    .ApplyQuotaAdmissionReconciliationV12Async(
                        options.SourceDatabase,
                        options.ExpectedPlanSha256!,
                        cancellationToken);
            }

            await WriteAsync(
                output,
                new
                {
                    eventName = "quota_reconcile_apply",
                    sourceDatabase = options.SourceDatabase,
                    result
                });
            return new QuotaReconcileCommandResult(true, 0);
        }
        catch (InvalidOperationException exception)
        {
            await WriteAsync(
                error,
                new
                {
                    eventName = "quota_reconcile_error",
                    exitCode = BlockedExitCode,
                    errorCode = "precondition_failed",
                    message = exception.Message,
                    sourceDatabase = options.SourceDatabase
                });
            return new QuotaReconcileCommandResult(true, BlockedExitCode);
        }
        catch (Exception exception) when (
            exception is IOException
                or UnauthorizedAccessException
                or Microsoft.Data.Sqlite.SqliteException)
        {
            await WriteAsync(
                error,
                new
                {
                    eventName = "quota_reconcile_error",
                    exitCode = OperationalFailureExitCode,
                    errorCode = "operational_failure",
                    message = exception.Message,
                    sourceDatabase = options.SourceDatabase
                });
            return new QuotaReconcileCommandResult(
                true,
                OperationalFailureExitCode);
        }
    }

    private static QuotaReconcileOptions Parse(IReadOnlyList<string> arguments)
    {
        var phase = arguments.Count >= 2
            ? arguments[1].Trim().ToLowerInvariant()
            : string.Empty;
        if (phase is not ("plan" or "apply"))
        {
            throw new ArgumentException(
                "quota-reconcile requires the explicit plan or apply phase.");
        }

        string? sourceDatabase = null;
        string? expectedPlanSha256 = null;
        for (var index = 2; index < arguments.Count; index++)
        {
            var option = arguments[index];
            if (option is not ("--source-db" or "--expect-plan-sha256"))
            {
                throw new ArgumentException(
                    $"Unexpected quota-reconcile argument '{option}'.");
            }

            if (index + 1 >= arguments.Count
                || arguments[index + 1].StartsWith("--", StringComparison.Ordinal))
            {
                throw new ArgumentException($"{option} requires a value.");
            }

            var value = arguments[++index];
            if (option == "--source-db")
            {
                if (sourceDatabase is not null)
                {
                    throw new ArgumentException(
                        "--source-db may be specified only once.");
                }

                sourceDatabase = Path.GetFullPath(value);
            }
            else
            {
                if (expectedPlanSha256 is not null)
                {
                    throw new ArgumentException(
                        "--expect-plan-sha256 may be specified only once.");
                }

                expectedPlanSha256 = value;
            }
        }

        if (sourceDatabase is null)
        {
            throw new ArgumentException("--source-db is required.");
        }

        if (phase == "plan" && expectedPlanSha256 is not null)
        {
            throw new ArgumentException(
                "The plan phase does not accept --expect-plan-sha256.");
        }

        if (phase == "apply" && expectedPlanSha256 is null)
        {
            throw new ArgumentException(
                "The apply phase requires --expect-plan-sha256.");
        }

        return new QuotaReconcileOptions(
            phase,
            sourceDatabase,
            expectedPlanSha256);
    }

    private static async Task WriteAsync(TextWriter writer, object value)
    {
        await writer.WriteLineAsync(JsonSerializer.Serialize(value, JsonOptions));
    }

    private sealed record QuotaReconcileOptions(
        string Phase,
        string SourceDatabase,
        string? ExpectedPlanSha256);
}
