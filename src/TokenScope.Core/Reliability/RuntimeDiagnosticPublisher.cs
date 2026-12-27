using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Domain;
using TokenScope.Core.Storage;

namespace TokenScope.Core.Reliability;

/// <summary>
/// Publishes replaceable diagnostics away from the heartbeat and supervisor
/// loop. The receipt lives outside the ledger, so a SQLite writer lock does
/// not prevent status and doctor from explaining the missed write.
/// </summary>
public sealed class RuntimeDiagnosticPublisher : IAsyncDisposable
{
    private const string ReceiptName = "runtime-diagnostic-writes.json";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string _dataDirectory;
    private readonly TelemetryRepository _repository;
    private readonly Func<string, Exception, Task> _logFailure;
    private readonly Dictionary<string, RuntimeDiagnosticWriteCounter> _writes = new(StringComparer.Ordinal);
    private Task _pending = Task.CompletedTask;

    public RuntimeDiagnosticPublisher(
        string dataDirectory,
        TelemetryRepository repository,
        Func<string, Exception, Task> logFailure)
    {
        _dataDirectory = dataDirectory;
        _repository = repository;
        _logFailure = logFailure;
        foreach (var item in Read(dataDirectory).Sources)
        {
            _writes[item.SourceId] = item;
        }
    }

    // Called only by the supervisor loop. Do not queue stale copies if the
    // previous write is still in progress; the next heartbeat offers a fresh one.
    public void Offer(
        Func<CancellationToken, Task<bool>> refreshStartup,
        SourceDiagnostic workerDiagnostic,
        CancellationToken cancellationToken)
    {
        if (_pending.IsCompleted)
        {
            _pending = Task.Run(
                () => PublishAsync(refreshStartup, workerDiagnostic, cancellationToken),
                CancellationToken.None);
        }
    }

    private async Task PublishAsync(
        Func<CancellationToken, Task<bool>> refreshStartup,
        SourceDiagnostic workerDiagnostic,
        CancellationToken cancellationToken)
    {
        var changed = await TrackAsync("tokenscope-startup", refreshStartup, cancellationToken);
        changed |= await TrackAsync(workerDiagnostic.SourceId, async token =>
        {
            await _repository.UpsertRuntimeSourceDiagnosticAsync(workerDiagnostic, token);
            return true;
        }, cancellationToken);

        if (!changed)
        {
            return;
        }

        try
        {
            var path = Path.Combine(_dataDirectory, ReceiptName);
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(
                new RuntimeDiagnosticWriteReport("observed", _writes.Values.ToArray()), Json));
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            await _logFailure("Runtime diagnostic write receipt failed", exception);
        }
    }

    private async Task<bool> TrackAsync(
        string sourceId,
        Func<CancellationToken, Task<bool>> write,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        var at = DateTimeOffset.UtcNow;
        var previous = _writes.GetValueOrDefault(sourceId)
                       ?? new RuntimeDiagnosticWriteCounter(sourceId, 0, 0, 0, null, null, null, null);
        try
        {
            if (!await write(cancellationToken))
            {
                return false;
            }

            _writes[sourceId] = previous with
            {
                Attempts = previous.Attempts + 1,
                LastResult = "published",
                LastAttemptAt = at
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception exception)
        {
            var code = exception switch
            {
                SqliteException { SqliteErrorCode: 5 } => "sqlite_busy",
                SqliteException { SqliteErrorCode: 6 } => "sqlite_locked",
                SqliteException => "sqlite_error",
                _ => "diagnostic_write_error"
            };
            _writes[sourceId] = previous with
            {
                Attempts = previous.Attempts + 1,
                Failures = previous.Failures + 1,
                BusyFailures = previous.BusyFailures + (code == "sqlite_busy" ? 1 : 0),
                LastResult = "failed",
                LastAttemptAt = at,
                LastFailureAt = DateTimeOffset.UtcNow,
                LastFailureCode = code
            };
        }

        return true;
    }

    public static RuntimeDiagnosticWriteReport Read(string dataDirectory)
    {
        try
        {
            using var receipt = File.Open(Path.Combine(dataDirectory, ReceiptName),
                FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return JsonSerializer.Deserialize<RuntimeDiagnosticWriteReport>(receipt, Json)
                is { State: "observed", Sources: not null } report
                ? report
                : new RuntimeDiagnosticWriteReport("unreadable", []);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return new RuntimeDiagnosticWriteReport("not_observed", []);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return new RuntimeDiagnosticWriteReport("unreadable", []);
        }
    }

    public ValueTask DisposeAsync() => new(_pending);
}
