using TokenScope.Core.IO;
using TokenScope.Core.Storage;

namespace TokenScope.Core.Ingestion;

// A plain rollout whose remaining bytes hold no newline cannot advance: reading them again finds
// the same unterminated tail and commits nothing. Hot and full rounds used to read that tail on
// every pass (the whole file when its only line is unterminated) without counting the bytes.
// When the ordinary read reaches the end of one on-disk generation, taken on its own handle before
// the first byte and after the last, and that tail holds no newline, the file sits out once the
// durable checkpoint the read left is committed (or was already the same), until that generation
// or that checkpoint changes. It stays unfinished throughout. Nothing is decided from length or
// last-write time alone; with no reliable generation (not Windows, no change time, no verified
// identity) every round reads as before. The memory is in-process only, so a restart checks
// every such file once.
public sealed partial class CodexResponseLedgerService
{
    // Touched only by the sweeps, which _sweepGate serializes.
    private readonly Dictionary<string, QuietTail> _quietTails = new(StringComparer.OrdinalIgnoreCase);

    // Files with nothing but zero bytes after the cursor, by their last read (see RolloutLineReader.IncompleteTailIsBlank).
    // They stay unfinished and are read again when they change, but they are no gap in the coverage.
    private readonly HashSet<string> _blankTails = new(StringComparer.OrdinalIgnoreCase);

    private sealed record QuietTail(SourceGeneration Generation, CodexResponseLedgerCheckpoint Checkpoint);

    // True only while the file is still the generation whose unterminated tail was last read in
    // full, the checkpoint is exactly the one that read left in place, and no read of it has
    // failed since. Any other answer forgets the file, so it goes through the ordinary read again.
    private bool IsQuietTail(FileInfo file, CodexResponseLedgerCheckpoint? checkpoint)
    {
        if (!_quietTails.TryGetValue(file.FullName, out var quiet)) return false;
        if (checkpoint is { Completed: false } && checkpoint == quiet.Checkpoint
            && !_failedSources.ContainsKey(file.FullName)
            && file.Exists && file.Length == quiet.Generation.Length
            && file.LastWriteTimeUtc.ToFileTimeUtc() == quiet.Generation.LastWriteTime
            && TryReadGeneration(file.FullName) == quiet.Generation)
        {
            return true;
        }

        _quietTails.Remove(file.FullName);
        return false;
    }

    private SourceGeneration? TryReadGeneration(string path)
    {
        try
        {
            return SourceGeneration.TryRead(_fixture?.RequireSourcePath(path) ?? path);
        }
        catch (Exception exception) when (SourcePathStatusRegistry.IsRecoverableSourceException(exception))
        {
            return null;
        }
    }

    // A full listing is every path still there: one it no longer has (deleted, archived,
    // renamed) gives up its entry instead of keeping it for the life of the process.
    private void KeepQuietTails(List<FileInfo> listed)
    {
        if (_quietTails.Count == 0) return;
        // Usually only one fragment among thousands of completed files.
        // Allocate for those fragments, not for the directory tree.
        var missing = new HashSet<string>(_quietTails.Keys, _quietTails.Comparer);
        foreach (var file in listed)
            if (missing.Remove(file.FullName) && missing.Count == 0) return;
        foreach (var path in missing) _quietTails.Remove(path);
    }
}
