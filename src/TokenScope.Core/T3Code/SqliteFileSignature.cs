namespace TokenScope.Core.T3Code;

/// <summary>
/// A read-only fingerprint of the three files SQLite keeps for one database.
/// Capture uses ordinary file reads only: it never opens a SQLite connection
/// and never memory-maps the files, so it leaves no locks or -wal/-shm files
/// behind when the external writer is absent.
/// </summary>
internal sealed class SqliteFileSignature : IEquatable<SqliteFileSignature>
{
    private const int MainHeadBytes = 100;
    private const int WalHeadBytes = 32;
    // The two header copies only. Bytes 96-135 hold the reader marks and the lock region: they change
    // when anyone merely reads the database, and a writer holds them locked.
    private const int ShmHeadBytes = 96;
    // The first two 48-byte wal-index headers are copies of the same header.
    private const int WalIndexHeaderBytes = 48;

    private readonly Part _main;
    private readonly Part _wal;
    private readonly Part _shm;

    private SqliteFileSignature(Part main, Part wal, Part shm)
    {
        _main = main;
        _wal = wal;
        _shm = shm;
    }

    /// <summary>
    /// Captures whether each of the database, -wal and -shm files exists, its
    /// byte length and its leading bytes. A missing file is recorded as absent,
    /// so a missing database yields a stable non-null signature saying so.
    /// Returns null when an existing file cannot be read, or when the two
    /// 48-byte wal-index header copies in -shm disagree because -shm is being
    /// rewritten (a torn header cannot prove the database is unchanged).
    /// </summary>
    public static SqliteFileSignature? Capture(string databasePath)
    {
        try
        {
            var main = ReadPart(databasePath, MainHeadBytes);
            var wal = ReadPart(databasePath + "-wal", WalHeadBytes);
            var shm = ReadPart(databasePath + "-shm", ShmHeadBytes);
            if (shm.Head.Length >= 2 * WalIndexHeaderBytes
                && !shm.Head.AsSpan(0, WalIndexHeaderBytes)
                    .SequenceEqual(shm.Head.AsSpan(WalIndexHeaderBytes, WalIndexHeaderBytes)))
                return null;
            return new SqliteFileSignature(main, wal, shm);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public bool Equals(SqliteFileSignature? other) =>
        other is not null && _main.SameAs(other._main) && _wal.SameAs(other._wal)
        && _shm.SameAs(other._shm);

    public override bool Equals(object? obj) => Equals(obj as SqliteFileSignature);

    public override int GetHashCode() => HashCode.Combine(
        _main.Exists, _main.Length, _wal.Exists, _wal.Length, _shm.Exists, _shm.Length);

    public static bool operator ==(SqliteFileSignature? left, SqliteFileSignature? right) =>
        left is null ? right is null : left.Equals(right);

    public static bool operator !=(SqliteFileSignature? left, SqliteFileSignature? right) => !(left == right);

    private static Part ReadPart(string path, int headBytes)
    {
        FileStream stream;
        try
        {
            // Unbuffered: a buffered stream would read 4096 bytes and touch the -shm lock region.
            stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, bufferSize: 0);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return Part.Absent;
        }
        using (stream)
        {
            var length = stream.Length;
            var head = new byte[(int)Math.Min(length, headBytes)];
            var read = 0;
            while (read < head.Length)
            {
                var count = stream.Read(head, read, head.Length - read);
                if (count == 0) break;
                read += count;
            }
            if (read != head.Length) Array.Resize(ref head, read);
            return new Part(true, length, head);
        }
    }

    private sealed class Part(bool exists, long length, byte[] head)
    {
        public static Part Absent { get; } = new(false, 0, []);

        public bool Exists { get; } = exists;
        public long Length { get; } = length;
        public byte[] Head { get; } = head;

        public bool SameAs(Part other) => Exists == other.Exists && Length == other.Length
            && Head.AsSpan().SequenceEqual(other.Head);
    }
}
