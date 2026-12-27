using Microsoft.Win32.SafeHandles;
using TokenScope.Core.IO;

namespace TokenScope.Core.History;

// A cold source whose final record has no newline yet used to look like work on every
// scheduled batch: the sweep read the same unterminated bytes again, restamped the unchanged
// checkpoint and marker, and counted a touched file, so the sweep back-off never grew and
// every batch announced a data change. Once a read has consumed every byte of one on-disk
// generation without completing a record, the source sits out until that generation or its
// durable checkpoint changes. Nothing is skipped on the strength of the length alone.
public sealed partial class CodexHistoryBackfill
{
    private readonly Dictionary<string, QuietTail> _quietTails =
        new(StringComparer.OrdinalIgnoreCase);

    private sealed record QuietTail(
        SourceGeneration Generation,
        HistoryBackfillCheckpoint Checkpoint);

    // Reuse the active reader's file identity. A change timestamp also catches
    // in-place writes that restore the original length and last-write timestamp.
    // The reading itself lives in TokenScope.Core.IO.SourceGeneration, shared with the
    // per-response ledger.
    private static SourceGeneration? TryReadSourceGeneration(string path) => SourceGeneration.TryRead(path);

    private static SourceGeneration? TryReadSourceGeneration(SafeFileHandle handle) => SourceGeneration.TryRead(handle);

    // True only while the file is still the generation whose tail was last read in full and
    // the durable checkpoint is exactly the one that read left behind. Any other answer
    // forgets the source, so it goes through every ordinary continuity check again.
    private bool IsQuietTail(
        FileInfo file,
        IReadOnlyDictionary<string, HistoryBackfillCheckpoint> checkpoints)
    {
        if (!_quietTails.TryGetValue(file.FullName, out var quiet))
        {
            return false;
        }

        if (checkpoints.TryGetValue(file.FullName, out var checkpoint)
            && checkpoint == quiet.Checkpoint
            && file.Exists
            && file.Length == quiet.Generation.Length
            && file.LastWriteTimeUtc.ToFileTimeUtc() == quiet.Generation.LastWriteTime
            && TryReadSourceGeneration(file.FullName) == quiet.Generation)
        {
            return true;
        }

        _quietTails.Remove(file.FullName);
        return false;
    }

    // The generation is read before the bytes are, so a change during or after the read makes
    // the next check fail instead of hiding the change.
    private void RememberQuietTail(
        FileInfo file,
        SourceGeneration? generation,
        HistoryBackfillCheckpoint durable)
    {
        if (generation is { } before
            && file.Exists
            && before.Length == file.Length
            && before.LastWriteTime == file.LastWriteTimeUtc.ToFileTimeUtc())
        {
            _quietTails[file.FullName] = new QuietTail(before, durable);
        }
        else
        {
            _quietTails.Remove(file.FullName);
        }
    }
}
