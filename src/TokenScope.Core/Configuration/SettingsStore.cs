using System.Security;
using System.Text.Json;

namespace TokenScope.Core.Configuration;

public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions SerializerOptions =
        new(JsonSerializerDefaults.Web)
        {
            WriteIndented = true
        };

    private readonly string _path;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private TokenScopeSettings _current;

    public SettingsStore(string path)
    {
        _path = Path.GetFullPath(path);
        _current = LoadOrDefault(_path, out var loadIssue);
        LastLoadIssue = loadIssue;
    }

    public TokenScopeSettings Current => _current;

    public string? LastLoadIssue { get; private set; }

    public event EventHandler<TokenScopeSettings>? Changed;

    public async Task<TokenScopeSettings> SaveAsync(
        TokenScopeSettings settings,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var normalized = settings.Normalize();
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var directory = Path.GetDirectoryName(_path)!;
            Directory.CreateDirectory(directory);
            var temporaryPath = Path.Combine(
                directory,
                $".{Path.GetFileName(_path)}.tmp-{Guid.NewGuid():N}");
            try
            {
                var bytes = JsonSerializer.SerializeToUtf8Bytes(
                    normalized,
                    SerializerOptions);
                await using (var stream = new FileStream(
                                 temporaryPath,
                                 FileMode.CreateNew,
                                 FileAccess.Write,
                                 FileShare.None,
                                 bufferSize: 16 * 1024,
                                 FileOptions.Asynchronous | FileOptions.WriteThrough))
                {
                    await stream.WriteAsync(bytes, cancellationToken);
                    await stream.FlushAsync(cancellationToken);
                    stream.Flush(flushToDisk: true);
                }

                if (File.Exists(_path))
                {
                    File.Replace(
                        temporaryPath,
                        _path,
                        _path + ".bak",
                        ignoreMetadataErrors: true);
                }
                else
                {
                    File.Move(temporaryPath, _path);
                }
            }
            catch
            {
                TryDelete(temporaryPath);
                throw;
            }

            _current = normalized;
            LastLoadIssue = null;
        }
        finally
        {
            _gate.Release();
        }

        Changed?.Invoke(this, normalized);
        return normalized;
    }

    private static TokenScopeSettings LoadOrDefault(
        string path,
        out string? loadIssue)
    {
        var backupPath = path + ".bak";
        if (TryLoad(path, out var primary, out var primaryFailure))
        {
            loadIssue = null;
            return primary!;
        }

        var primaryExists = File.Exists(path);
        string? quarantinedPath = null;
        if (primaryExists)
        {
            quarantinedPath = QuarantineCorruptSettings(path);
        }

        if (TryLoad(backupPath, out var backup, out var backupFailure))
        {
            loadIssue = primaryExists
                ? quarantinedPath is null
                    ? $"Primary settings were unreadable ({primaryFailure}) and the backup was loaded."
                    : $"Primary settings were unreadable and moved to '{quarantinedPath}'; the backup was loaded."
                : "Primary settings were missing; the backup was loaded.";
            return backup!;
        }

        loadIssue = primaryExists || File.Exists(backupPath)
            ? $"Settings recovery failed. Primary: {primaryFailure ?? "missing"}; "
              + $"backup: {backupFailure ?? "missing"}."
            : null;
        return new TokenScopeSettings();
    }

    private static bool TryLoad(
        string path,
        out TokenScopeSettings? settings,
        out string? failure)
    {
        settings = null;
        failure = null;
        if (!File.Exists(path))
        {
            return false;
        }

        try
        {
            var json = File.ReadAllText(path);
            settings = (JsonSerializer.Deserialize<TokenScopeSettings>(
                            json,
                            SerializerOptions)
                        ?? new TokenScopeSettings())
                .Normalize();
            return true;
        }
        catch (Exception exception) when (
            exception is JsonException
                or NotSupportedException
                or IOException
                or UnauthorizedAccessException
                or SecurityException)
        {
            failure = exception.GetType().Name;
            return false;
        }
    }

    private static string? QuarantineCorruptSettings(string path)
    {
        try
        {
            var directory = Path.GetDirectoryName(path)!;
            var fileName = Path.GetFileNameWithoutExtension(path);
            var extension = Path.GetExtension(path);
            var timestamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmssfff");
            var quarantinePath = Path.Combine(
                directory,
                $"{fileName}.corrupt-{timestamp}{extension}");
            File.Move(path, quarantinePath);
            return quarantinePath;
        }
        catch (Exception exception) when (
            exception is IOException
                or UnauthorizedAccessException
                or SecurityException)
        {
            return null;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (
            exception is IOException
                or UnauthorizedAccessException
                or SecurityException)
        {
        }
    }
}
