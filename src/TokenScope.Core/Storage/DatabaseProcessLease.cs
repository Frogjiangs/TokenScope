using TokenScope.Core.Configuration;

namespace TokenScope.Core.Storage;

/// <summary>
/// Serializes TokenScope writers for one canonical database across processes.
/// Read-only audit and online-backup paths deliberately do not take this lease.
/// </summary>
public sealed class DatabaseProcessLease : IDisposable
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, LeaseState> States =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly string _databasePath;
    private bool _disposed;

    private DatabaseProcessLease(string databasePath)
    {
        _databasePath = databasePath;
    }

    public static DatabaseProcessLease AcquireWriter(string databasePath, FixtureSources? fixture = null)
    {
        var canonical = Path.GetFullPath(databasePath);
        var directory = Path.GetDirectoryName(canonical)
            ?? throw new InvalidOperationException("The database path does not have a parent directory.");
        lock (Gate)
        {
            FixtureSources.ValidateDataDirectory(directory, fixture);
            if (States.TryGetValue(canonical, out var existing))
            {
                existing.ReferenceCount++;
                return new DatabaseProcessLease(canonical);
            }

            Directory.CreateDirectory(directory);
            var leasePath = canonical + ".writer.lock";
            FileStream stream;
            try
            {
                stream = new FileStream(
                    leasePath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.Read,
                    bufferSize: 1,
                    FileOptions.None);
            }
            catch (IOException exception)
            {
                throw new InvalidOperationException(
                    "Another TokenScope writer is using this database. "
                    + "Close it before applying repair or maintenance.",
                    exception);
            }

            try
            {
                // The preceding writer could have claimed a fresh directory
                // as a fixture between our preliminary check and lock.
                FixtureSources.ValidateDataDirectory(directory, fixture);
            }
            catch
            {
                stream.Dispose();
                throw;
            }

            States.Add(canonical, new LeaseState(stream));
            return new DatabaseProcessLease(canonical);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        lock (Gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (!States.TryGetValue(_databasePath, out var state))
            {
                return;
            }

            state.ReferenceCount--;
            if (state.ReferenceCount == 0)
            {
                States.Remove(_databasePath);
                state.Stream.Dispose();
            }
        }
    }

    private sealed class LeaseState(FileStream stream)
    {
        public FileStream Stream { get; } = stream;
        public int ReferenceCount { get; set; } = 1;
    }
}
