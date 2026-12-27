using System.Text.Json;
using TokenScope.Core.Diagnostics;
using TokenScope.Core.Configuration;
using TokenScope.Core.Domain;

internal sealed record ReadOnlyStatusCommandResult(bool Handled, int ExitCode);

internal static class ReadOnlyStatusCommand
{
    private const int UsageExitCode = 64;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static async Task<ReadOnlyStatusCommandResult> TryRunAsync(
        string[] arguments,
        TextWriter output,
        TextWriter error,
        CancellationToken cancellationToken = default)
    {
        if (arguments.Length == 0
            || arguments[0] is not ("status" or "doctor"))
        {
            return new ReadOnlyStatusCommandResult(false, 0);
        }

        if (!TryParse(arguments, out var options))
        {
            await error.WriteLineAsync(
                JsonSerializer.Serialize(
                    new ReadOnlyUsageError(
                        ReadOnlyStatusDocument.ContractName,
                        ReadOnlyStatusDocument.CurrentContractVersion,
                        true,
                        "usage_error",
                        "invalid_arguments"),
                    JsonOptions));
            return new ReadOnlyStatusCommandResult(true, UsageExitCode);
        }

        var databasePath = Path.Combine(options.DataDirectory, "tokenscope.db");
        var inspection = options.Command == "status"
            ? ReadOnlyInspectionLevel.Metadata
            : options.Full
                ? ReadOnlyInspectionLevel.Full
                : ReadOnlyInspectionLevel.Quick;
        var document = await new ReadOnlyStatusService().InspectAsync(
            databasePath,
            inspection,
            cancellationToken);
        try
        {
            document = document with { Fixture = FixtureSources.ReadStatus(options.DataDirectory) };
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            await error.WriteLineAsync("The fixture source status could not be read.");
            return new ReadOnlyStatusCommandResult(true, 2);
        }
        await output.WriteLineAsync(JsonSerializer.Serialize(document, JsonOptions));
        return new ReadOnlyStatusCommandResult(
            true,
            document.State switch
            {
                "healthy" => 0,
                "degraded" => 1,
                _ => 2
            });
    }

    private static bool TryParse(
        IReadOnlyList<string> arguments,
        out ReadOnlyCommandOptions options)
    {
        var command = arguments[0];
        string? dataDirectory = null;
        var full = false;
        for (var index = 1; index < arguments.Count; index++)
        {
            var argument = arguments[index];
            switch (argument)
            {
                case "--data-dir" when dataDirectory is null:
                    if (index + 1 >= arguments.Count
                        || arguments[index + 1].StartsWith("--", StringComparison.Ordinal))
                    {
                        options = default!;
                        return false;
                    }

                    dataDirectory = arguments[++index];
                    break;
                case "--full" when command == "doctor" && !full:
                    full = true;
                    break;
                default:
                    options = default!;
                    return false;
            }
        }

        try
        {
            dataDirectory ??= Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "TokenScope");
            if (string.IsNullOrWhiteSpace(dataDirectory))
            {
                options = default!;
                return false;
            }

            options = new ReadOnlyCommandOptions(
                command,
                Path.GetFullPath(dataDirectory),
                full);
            return true;
        }
        catch (Exception exception) when (
            exception is ArgumentException
                or NotSupportedException
                or PathTooLongException)
        {
            options = default!;
            return false;
        }
    }

    private sealed record ReadOnlyCommandOptions(
        string Command,
        string DataDirectory,
        bool Full);

    private sealed record ReadOnlyUsageError(
        string Contract,
        int ContractVersion,
        bool ReadOnly,
        string State,
        string Code);
}
