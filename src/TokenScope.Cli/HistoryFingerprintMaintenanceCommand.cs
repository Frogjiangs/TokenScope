using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Accounting;
using TokenScope.Core.Configuration;
using TokenScope.Core.Storage;

internal static class HistoryFingerprintMaintenanceCommand
{
    private const string Confirmation = "COMPACT_V10_VERIFIED";
    private const int DefaultMaxSources = 25;
    private const int MinimumMaxSources = 1;
    private const int MaximumMaxSources = 100;

    public static async Task<(bool Handled, int ExitCode)> TryRunAsync(
        string[] arguments,
        TextWriter output,
        TextWriter error,
        CancellationToken cancellationToken = default)
    {
        if (!arguments.Contains(
                "--fingerprint-maintenance",
                StringComparer.OrdinalIgnoreCase))
        {
            return (false, 0);
        }

        if (!TryParseArguments(arguments, out var options, out var parseError))
        {
            await error.WriteLineAsync(parseError);
            return (true, 2);
        }

        var databasePath = Path.Combine(
            Path.GetFullPath(options.DataDirectory),
            "tokenscope.db");
        if (!File.Exists(databasePath))
        {
            await error.WriteLineAsync("The requested TokenScope database does not exist.");
            return (true, 2);
        }

        if (options.OnlineBackupTo is not null)
        {
            return await CreateOnlineBackupAsync(
                databasePath,
                Path.GetFullPath(options.OnlineBackupTo),
                output,
                error,
                cancellationToken);
        }

        if (options.AuditOnly)
        {
            return await WriteReadOnlyAuditAsync(
                databasePath,
                output,
                cancellationToken);
        }

        DatabaseProcessLease databaseProcessLease;
        try
        {
            databaseProcessLease = DatabaseProcessLease.AcquireWriter(databasePath);
        }
        catch (InvalidOperationException exception)
        {
            await error.WriteLineAsync(exception.Message);
            return (true, 1);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidDataException or JsonException)
        {
            await error.WriteLineAsync(exception.Message);
            return (true, 2);
        }

        using var databaseProcessLeaseScope = databaseProcessLease;

        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync(
            cancellationToken,
            runAccountingQualityDiagnostic: false);
        var status = await repository.GetHistoryFingerprintCompactionStatusAsync(
            cancellationToken);
        await WriteStatusAsync(output, "fingerprint_maintenance_started", status);

        do
        {
            var batch = await repository.CompactHistoryFingerprintSourcesAsync(
                options.MaxSources,
                cancellationToken);
            await output.WriteLineAsync(
                JsonSerializer.Serialize(
                    new
                    {
                        eventName = "fingerprint_maintenance_batch",
                        batch.SourcesCompacted,
                        batch.FingerprintsCompacted,
                        batch.CompressedBytes,
                        batch.SourcesRemaining,
                        batch.FailureCodes
                    }));
            if (batch.FailureCodes.Count > 0)
            {
                return (true, 1);
            }

            status = await repository.GetHistoryFingerprintCompactionStatusAsync(
                cancellationToken);
            if (!options.UntilClean || status.DirtySources + status.FailedSources == 0)
            {
                break;
            }

            if (batch.SourcesCompacted == 0)
            {
                await error.WriteLineAsync(
                    "Fingerprint maintenance made no progress while dirty sources remained.");
                return (true, 1);
            }
        }
        while (true);

        if (options.Promote)
        {
            var parity = await repository.PromoteHistoryFingerprintV10Async(
                options.DropLegacy,
                cancellationToken);
            await output.WriteLineAsync(
                JsonSerializer.Serialize(
                    new
                    {
                        eventName = "fingerprint_promotion_parity",
                        parity.IsMatch,
                        parity.SourcesCompared,
                        parity.FingerprintsCompared,
                        parity.FailureCode
                    }));
        }

        if (options.Vacuum)
        {
            var reclaim = await repository.ReclaimContentStorageAsync(
                cancellationToken);
            await output.WriteLineAsync(
                JsonSerializer.Serialize(
                    new
                    {
                        eventName = "fingerprint_storage_reclaim",
                        reclaim.State,
                        reclaim.Changed,
                        reclaim.ErrorCode,
                        reclaim.Preflight.AvailableBytes,
                        reclaim.Preflight.RequiredFreeBytes,
                        beforeBytes = reclaim.Before.DatabaseBytes,
                        afterBytes = reclaim.After?.DatabaseBytes
                    }));
            if (reclaim.State is "blocked" or "failed")
            {
                return (true, 1);
            }
        }

        status = await repository.GetHistoryFingerprintCompactionStatusAsync(
            cancellationToken);
        await WriteStatusAsync(output, "fingerprint_maintenance_completed", status);
        return (true, 0);
    }

    private static async Task<(bool Handled, int ExitCode)> WriteReadOnlyAuditAsync(
        string databasePath,
        TextWriter output,
        CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder
            {
                DataSource = databasePath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
                DefaultTimeout = 30
            }.ToString());
        await connection.OpenAsync(cancellationToken);

        var integrity = Convert.ToString(
            await ScalarAsync(
                connection,
                "PRAGMA quick_check;",
                cancellationToken));
        var schemaVersion = Convert.ToInt32(
            await ScalarAsync(
                connection,
                "PRAGMA user_version;",
                cancellationToken));
        var sessions = Convert.ToInt64(
            await ScalarAsync(
                connection,
                "SELECT COUNT(*) FROM sessions;",
                cancellationToken));
        var tokenSamples = Convert.ToInt64(
            await ScalarAsync(
                connection,
                "SELECT COUNT(*) FROM token_samples;",
                cancellationToken));
        var exactEligibility =
            TokenAccountingContract.BuildCanonicalExactEligibilitySql("ts");
        var exactSamples = Convert.ToInt64(
            await ScalarAsync(
                connection,
                $"SELECT COUNT(*) FROM token_samples ts WHERE {exactEligibility};",
                cancellationToken));
        var exactDeltaTotal = Convert.ToInt64(
            await ScalarAsync(
                connection,
                $"""
                SELECT COALESCE(SUM(ts.delta_total_tokens), 0)
                FROM token_samples ts
                WHERE {exactEligibility};
                """,
                cancellationToken));
        var allLegacyRows = Convert.ToInt64(
            await ScalarAsync(
                connection,
                "SELECT COUNT(*) FROM history_token_fingerprints;",
                cancellationToken));
        var legacyRows = Convert.ToInt64(
            await ScalarAsync(
                connection,
                $"""
                SELECT COUNT(*)
                FROM history_token_fingerprints
                WHERE quality_epoch = {TelemetryRepository.CurrentQualityEpoch}
                  AND replay_contract_version =
                      {TelemetryRepository.CurrentHistoryReplayContract};
                """,
                cancellationToken));
        var hasCompactTables = Convert.ToInt64(
            await ScalarAsync(
                connection,
                """
                SELECT COUNT(*)
                FROM sqlite_master
                WHERE type = 'table'
                  AND name = 'history_fingerprint_v10_sources';
                """,
                cancellationToken)) == 1;
        var compactSources = hasCompactTables
            ? Convert.ToInt64(
                await ScalarAsync(
                    connection,
                    """
                    SELECT COUNT(*)
                    FROM history_fingerprint_v10_sources
                    WHERE state = 'clean';
                    """,
                    cancellationToken))
            : 0;
        var compactFingerprints = hasCompactTables
            ? Convert.ToInt64(
                await ScalarAsync(
                    connection,
                    """
                    SELECT COALESCE(SUM(fingerprint_count), 0)
                    FROM history_fingerprint_v10_sources
                    WHERE state = 'clean';
                    """,
                    cancellationToken))
            : 0;
        var mode = hasCompactTables
            ? Convert.ToString(
                await ScalarAsync(
                    connection,
                    """
                    SELECT COALESCE(
                        (SELECT mode
                         FROM history_fingerprint_v10_meta
                         WHERE singleton = 1),
                        'shadow');
                    """,
                    cancellationToken))
            : "legacy";

        await output.WriteLineAsync(
            JsonSerializer.Serialize(
                new
                {
                    eventName = "fingerprint_read_only_audit",
                    integrity,
                    schemaVersion,
                    sessions,
                    tokenSamples,
                    exactSamples,
                    exactDeltaTotal,
                    legacyRows,
                    retainedLegacyAuditRows = allLegacyRows - legacyRows,
                    compactSources,
                    compactFingerprints,
                    mode
                }));
        return (
            true,
            string.Equals(integrity, "ok", StringComparison.OrdinalIgnoreCase)
                ? 0
                : 1);
    }

    private static async Task<object?> ScalarAsync(
        SqliteConnection connection,
        string sql,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync(cancellationToken);
    }

    private static async Task<(bool Handled, int ExitCode)> CreateOnlineBackupAsync(
        string databasePath,
        string destinationPath,
        TextWriter output,
        TextWriter error,
        CancellationToken cancellationToken)
    {
        if (File.Exists(destinationPath))
        {
            await error.WriteLineAsync("The online-backup destination already exists.");
            return (true, 2);
        }

        var destinationDirectory = Path.GetDirectoryName(destinationPath);
        if (string.IsNullOrWhiteSpace(destinationDirectory))
        {
            await error.WriteLineAsync("The online-backup destination has no parent directory.");
            return (true, 2);
        }

        try { FixtureSources.ValidateDataDirectory(destinationDirectory, fixture: null); }
        catch (Exception exception) when (exception is ArgumentException or InvalidDataException or JsonException)
        {
            await error.WriteLineAsync(exception.Message);
            return (true, 2);
        }

        Directory.CreateDirectory(destinationDirectory);
        var sourceFootprint = new FileInfo(databasePath).Length;
        var drive = new DriveInfo(Path.GetPathRoot(destinationPath)!);
        if (!drive.IsReady
            || drive.AvailableFreeSpace < sourceFootprint + 8L * 1024 * 1024)
        {
            await error.WriteLineAsync(
                "The online backup was blocked because verified free space is insufficient.");
            return (true, 1);
        }

        try
        {
            await using var source = new SqliteConnection(
                new SqliteConnectionStringBuilder
                {
                    DataSource = databasePath,
                    Mode = SqliteOpenMode.ReadOnly,
                    Pooling = false,
                    DefaultTimeout = 30
                }.ToString());
            await using var destination = new SqliteConnection(
                new SqliteConnectionStringBuilder
                {
                    DataSource = destinationPath,
                    Mode = SqliteOpenMode.ReadWriteCreate,
                    Pooling = false,
                    DefaultTimeout = 30
                }.ToString());
            await source.OpenAsync(cancellationToken);
            await destination.OpenAsync(cancellationToken);
            source.BackupDatabase(destination);
            await using var verify = destination.CreateCommand();
            verify.CommandText = "PRAGMA quick_check;";
            var result = Convert.ToString(
                await verify.ExecuteScalarAsync(cancellationToken));
            if (!string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase))
            {
                await destination.CloseAsync();
                File.Delete(destinationPath);
                await error.WriteLineAsync("The online backup failed quick_check verification.");
                return (true, 1);
            }

            await output.WriteLineAsync(
                JsonSerializer.Serialize(
                    new
                    {
                        eventName = "fingerprint_online_backup_completed",
                        destinationPath,
                        bytes = new FileInfo(destinationPath).Length,
                        integrity = "quick_check_ok"
                    }));
            return (true, 0);
        }
        catch
        {
            if (File.Exists(destinationPath))
            {
                File.Delete(destinationPath);
            }

            throw;
        }
    }

    private static async Task WriteStatusAsync(
        TextWriter output,
        string eventName,
        HistoryFingerprintCompactionStatus status)
    {
        await output.WriteLineAsync(
            JsonSerializer.Serialize(
                new
                {
                    eventName,
                    status.Mode,
                    status.LegacyRows,
                    status.CompactSources,
                    status.DirtySources,
                    status.FailedSources,
                    status.CompactFingerprints,
                    status.CompressedBytes,
                    status.LastUpdatedAt
                }));
    }

    private static bool TryParseArguments(
        string[] arguments,
        out FingerprintMaintenanceOptions options,
        out string error)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < arguments.Length; index++)
        {
            var argument = arguments[index];
            if (!argument.StartsWith("--", StringComparison.Ordinal))
            {
                options = default!;
                error = $"Unexpected positional argument '{argument}'.";
                return false;
            }

            var key = argument[2..];
            if (!KnownOptions.Contains(key))
            {
                options = default!;
                error = $"Unknown fingerprint-maintenance option '--{key}'.";
                return false;
            }

            if (!present.Add(key))
            {
                options = default!;
                error = $"Duplicate fingerprint-maintenance option '--{key}'.";
                return false;
            }

            var hasFollowingValue = index + 1 < arguments.Length
                                    && !arguments[index + 1].StartsWith(
                                        "--",
                                        StringComparison.Ordinal);
            if (ValueRequiredOptions.Contains(key) && !hasFollowingValue)
            {
                options = default!;
                error = $"Option '--{key}' requires a value.";
                return false;
            }

            var value = hasFollowingValue ? arguments[++index] : "true";
            values.Add(key, value);
        }

        if (!values.TryGetValue("data-dir", out var dataDirectory)
            || string.IsNullOrWhiteSpace(dataDirectory))
        {
            options = default!;
            error = "--data-dir is required for fingerprint maintenance.";
            return false;
        }

        if (!TryReadBoolean(values, "fingerprint-maintenance", out var marker)
            || !marker)
        {
            options = default!;
            error = "--fingerprint-maintenance accepts only the value true.";
            return false;
        }

        foreach (var key in BooleanOptions)
        {
            if (!TryReadBoolean(values, key, out _))
            {
                options = default!;
                error = $"Option '--{key}' accepts only true or false.";
                return false;
            }
        }

        var maxSources = DefaultMaxSources;
        if (values.TryGetValue("max-sources", out var rawMaxSources)
            && (!int.TryParse(rawMaxSources, out maxSources)
                || maxSources is < MinimumMaxSources or > MaximumMaxSources))
        {
            options = default!;
            error = $"--max-sources must be an integer from {MinimumMaxSources} to {MaximumMaxSources}.";
            return false;
        }

        _ = TryReadBoolean(values, "audit-only", out var auditOnly);
        _ = TryReadBoolean(values, "until-clean", out var untilClean);
        _ = TryReadBoolean(values, "promote", out var promote);
        _ = TryReadBoolean(values, "drop-legacy", out var dropLegacy);
        _ = TryReadBoolean(values, "vacuum", out var vacuum);
        values.TryGetValue("online-backup-to", out var onlineBackupTo);
        values.TryGetValue("confirm-drop-legacy", out var confirmation);

        if (string.IsNullOrWhiteSpace(onlineBackupTo))
        {
            if (present.Contains("online-backup-to"))
            {
                options = default!;
                error = "--online-backup-to must not be empty.";
                return false;
            }

            onlineBackupTo = null;
        }

        var mutationOptionsPresent =
            present.Contains("max-sources")
            || present.Contains("until-clean")
            || present.Contains("promote")
            || present.Contains("drop-legacy")
            || present.Contains("vacuum")
            || present.Contains("confirm-drop-legacy");
        if (onlineBackupTo is not null && (auditOnly || mutationOptionsPresent))
        {
            options = default!;
            error = "--online-backup-to cannot be combined with audit or mutation options.";
            return false;
        }

        if (auditOnly && mutationOptionsPresent)
        {
            options = default!;
            error = "--audit-only cannot be combined with mutation options.";
            return false;
        }

        if (dropLegacy && !promote)
        {
            options = default!;
            error = "--drop-legacy requires --promote true.";
            return false;
        }

        if (present.Contains("confirm-drop-legacy") && !dropLegacy)
        {
            options = default!;
            error = "--confirm-drop-legacy is valid only with --drop-legacy true.";
            return false;
        }

        if (dropLegacy
            && !string.Equals(confirmation, Confirmation, StringComparison.Ordinal))
        {
            options = default!;
            error = $"Dropping legacy rows requires --confirm-drop-legacy {Confirmation}.";
            return false;
        }

        options = new FingerprintMaintenanceOptions(
            dataDirectory,
            onlineBackupTo,
            auditOnly,
            maxSources,
            untilClean,
            promote,
            dropLegacy,
            vacuum);
        error = string.Empty;
        return true;
    }

    private static bool TryReadBoolean(
        IReadOnlyDictionary<string, string> values,
        string key,
        out bool value)
    {
        if (!values.TryGetValue(key, out var raw))
        {
            value = false;
            return true;
        }

        return bool.TryParse(raw, out value);
    }

    private static readonly HashSet<string> KnownOptions = new(
        new[]
        {
            "fingerprint-maintenance",
            "data-dir",
            "online-backup-to",
            "audit-only",
            "max-sources",
            "until-clean",
            "promote",
            "drop-legacy",
            "confirm-drop-legacy",
            "vacuum"
        },
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> ValueRequiredOptions = new(
        new[]
        {
            "data-dir",
            "online-backup-to",
            "max-sources",
            "confirm-drop-legacy"
        },
        StringComparer.OrdinalIgnoreCase);

    private static readonly string[] BooleanOptions =
    {
        "audit-only",
        "until-clean",
        "promote",
        "drop-legacy",
        "vacuum"
    };

    private sealed record FingerprintMaintenanceOptions(
        string DataDirectory,
        string? OnlineBackupTo,
        bool AuditOnly,
        int MaxSources,
        bool UntilClean,
        bool Promote,
        bool DropLegacy,
        bool Vacuum);
}
