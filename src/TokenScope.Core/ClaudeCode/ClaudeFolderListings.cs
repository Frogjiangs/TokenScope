using System.IO.Enumeration;
using TokenScope.Core.IO;

namespace TokenScope.Core.ClaudeCode;

/// <summary>
/// What was in each transcript folder when a full round listed it. A round still visits every folder and asks for the
/// live values of every file in it; it only does not list a folder again that says itself that no entry came, went or
/// changed its name since.
/// <para>
/// A listing is made again when the stamp of its folder moved, when it was made within two seconds of the last change
/// (the change time has steps of some milliseconds, so another change could carry the same one), when something in it
/// became a link, after ten minutes in any case, and whenever everything is to be read again. It is not kept at all when
/// the folder has no stamp that proves anything (<see cref="SourceFileStat.ReadFolder"/>), when the folder changed
/// meanwhile, and when it showed nothing: access denied looks the same.
/// </para>
/// </summary>
/// <remarks>Only in memory, and only for the one thread that runs the rounds.</remarks>
internal sealed class ClaudeFolderListings
{
    internal static readonly TimeSpan Settled = TimeSpan.FromSeconds(2);
    internal static readonly TimeSpan Longest = TimeSpan.FromMinutes(10);

    private static readonly EnumerationOptions Options = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint
    };

    /// <param name="Files">Transcripts, in the order of their names.</param>
    /// <param name="SideCalls">Records of side calls, in the order of the listing.</param>
    /// <param name="Folders">Folders below, in the order of their names.</param>
    internal sealed record Listing(FileInfo[] Files, FileInfo[] SideCalls, string[] Folders)
    {
        public SourceFolderStamp Stamp { get; init; }
        public long ListedAt { get; init; }
        public int Round { get; set; }

        public bool Holds(SourceFolderStamp now, long milliseconds) => Stamp == now
            && milliseconds >= ListedAt && milliseconds - ListedAt < (long)Longest.TotalMilliseconds
            && !Files.Any(IsLink) && !SideCalls.Any(IsLink) && Folders.All(SourceFileStat.IsPlainFolder);

        // As the last round left it. Nothing is asked here; a file that could not be read then is no reason to skip the folder.
        private static bool IsLink(FileInfo file)
        {
            try
            {
                return (file.Attributes & FileAttributes.ReparsePoint) != 0;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return true;
            }
        }
    }

    // Names that differ only in case can be two folders.
    private readonly Dictionary<string, Listing> _kept = new(StringComparer.Ordinal);
    private int _round;

    /// <summary>How many folders were listed so far.</summary>
    public long Listed { get; private set; }

    public void BeginRound() => _round++;

    /// <summary>After a round that saw every folder: what it did not meet is gone.</summary>
    public void EndRound()
    {
        foreach (var (folder, listing) in _kept)
            if (listing.Round != _round) _kept.Remove(folder);
    }

    /// <param name="again">List the folder whatever is known about it.</param>
    public Listing Read(string folder, bool withSideCalls, bool again, long milliseconds)
    {
        var stamp = SourceFileStat.ReadFolder(folder);
        if (!again && stamp is { } now && _kept.TryGetValue(folder, out var kept) && kept.Holds(now, milliseconds))
        {
            kept.Round = _round;
            return kept;
        }

        _kept.Remove(folder);
        var begun = DateTime.UtcNow;
        var files = new List<FileInfo>();
        var sideCalls = new List<FileInfo>();
        var folders = new List<string>();
        var entries = new FileSystemEnumerable<(string? Folder, FileInfo? File)>(
            folder, static (ref FileSystemEntry e) => e.IsDirectory
                ? (e.ToSpecifiedFullPath(), null) : (null, (FileInfo)e.ToFileSystemInfo()), Options);
        var any = false;
        foreach (var (child, file) in entries)
        {
            any = true;
            if (child is not null) folders.Add(child);
            else if (file!.Name.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)) files.Add(file);
            else if (withSideCalls && file.Name.EndsWith(".jsonl.record", StringComparison.OrdinalIgnoreCase)) sideCalls.Add(file);
        }
        Listed++;

        files.Sort(static (left, right) => StringComparer.OrdinalIgnoreCase.Compare(left.FullName, right.FullName));
        folders.Sort(StringComparer.OrdinalIgnoreCase);
        var listing = new Listing([.. files], [.. sideCalls], [.. folders]) { ListedAt = milliseconds, Round = _round, Stamp = stamp ?? default };
        if (any && stamp is { } before && begun.ToFileTimeUtc() - before.Changed >= Settled.Ticks && SourceFileStat.ReadFolder(folder) == before)
            _kept[folder] = listing;
        return listing;
    }
}
