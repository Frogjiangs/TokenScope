using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace TokenScope.Core.IO;

/// <summary>
/// What a folder says about itself. NTFS moves the change time whenever an entry comes, goes or gets another name, even
/// when somebody sets the other times back afterwards, so between two equal stamps the folder kept its entries.
/// </summary>
internal readonly record struct SourceFolderStamp(long Volume, long IdLow, long IdHigh, long Created, long Written, long Changed, uint Attributes);

/// <summary>
/// The one way whole-tree rounds ask whether a source file changed. Every reader keeps its own
/// rounds and asks about each file at the moment it always did; nothing is remembered between
/// rounds or shared between readers, so no answer can be older than the question.
/// <para>
/// <see cref="FileInfo.Refresh"/> opens and closes the file inside the system. With thousands of
/// rollouts and several readers those calls alone were a quarter of a core.
/// <c>GetFileInformationByName</c> (Windows 11 24H2) reads the same live values without opening
/// the file, at a small part of the cost. A folder listing is not enough: the length and time in
/// it lag behind a writer that keeps its handle open.
/// </para>
/// </summary>
internal static class SourceFileStat
{
    private const int FileStatBasicByNameInfo = 3;
    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;
    // From MAX_PATH on the answer depends on a prefix that only the framework's own calls add.
    private const int LongestPlainPath = 247;

    // FILE_STAT_BASIC_INFORMATION; only the members compared here.
    [StructLayout(LayoutKind.Explicit, Size = 104)]
    private struct FileStatBasicInformation
    {
        [FieldOffset(8)] public long CreationTime;
        [FieldOffset(24)] public long LastWriteTime;
        [FieldOffset(32)] public long ChangeTime;
        [FieldOffset(48)] public long EndOfFile;
        [FieldOffset(56)] public uint FileAttributes;
        [FieldOffset(68)] public uint DeviceType;
        [FieldOffset(72)] public uint DeviceCharacteristics;
        [FieldOffset(80)] public long VolumeSerialNumber;
        [FieldOffset(88)] public long FileIdLow;
        [FieldOffset(96)] public long FileIdHigh;
    }

    private const uint FileDeviceDisk = 7;
    private const uint FileRemoteDevice = 0x10;
    private static readonly ConcurrentDictionary<long, bool> NtfsVolumes = new();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool GetFileInformationByName(
        string fileName, int informationClass, out FileStatBasicInformation information, uint size);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool GetVolumePathNameW(string fileName, [Out] char[] volumePath, uint length);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool GetVolumeInformationW(string rootPath, nint name, uint nameLength, nint serial, nint longestName,
        nint flags, [Out] char[] fileSystem, uint fileSystemLength);

    private static volatile bool _available = OperatingSystem.IsWindows();

    /// <summary>
    /// Leaves <paramref name="file"/> exactly as <see cref="FileInfo.Refresh"/> would. The full
    /// call is skipped only when the live length, times and attributes are the ones the object
    /// already holds, from the folder listing or from its last refresh.
    /// <para>
    /// The full call after every difference is needed, not just convenient: it makes NTFS bring
    /// the folder entry up to date, and that is what tells the folder watchers about growth
    /// behind an open handle. The cheap query does not do that.
    /// </para>
    /// </summary>
    internal static void RefreshLive(this FileInfo file)
    {
        if (!HoldsLiveValues(file)) file.Refresh();
    }

    /// <summary>The answer of <see cref="File.Exists(string)"/>, cheap for the many paths that are gone.</summary>
    internal static bool Exists(string path)
    {
        if (TryRead(path, out _, out var error)) return File.Exists(path);
        return error is not (ErrorFileNotFound or ErrorPathNotFound) && File.Exists(path);
    }

    /// <summary>
    /// Null when equal stamps would prove nothing: a link, whose target has times of its own, a network share, another
    /// file system than NTFS, or a query that is not answered.
    /// </summary>
    internal static SourceFolderStamp? ReadFolder(string path)
    {
        if (!TryRead(path, out var live, out _) || !IsPlainFolder(live) || live.ChangeTime <= 0
            || !LocalNtfs(path, live)) return null;
        return new(live.VolumeSerialNumber, live.FileIdLow, live.FileIdHigh, live.CreationTime, live.LastWriteTime, live.ChangeTime, live.FileAttributes);
    }

    /// <summary>A folder can become a link without a word from the folder it is in.</summary>
    internal static bool IsPlainFolder(string path) => TryRead(path, out var live, out _) && IsPlainFolder(live);

    private static bool IsPlainFolder(in FileStatBasicInformation live) =>
        ((FileAttributes)live.FileAttributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory;

    private static bool LocalNtfs(string path, in FileStatBasicInformation live) =>
        live.DeviceType == FileDeviceDisk && (live.DeviceCharacteristics & FileRemoteDevice) == 0
        && NtfsVolumes.GetOrAdd(live.VolumeSerialNumber, static (_, name) => IsNtfs(name), path);

    // These probes are for normal drive paths only. In particular don't issue an extra
    // request to a UNC provider (including WSL), or interpret a device path ourselves.
    internal static bool IsDrivePath(string path) =>
        path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\';

    internal static bool TryPlainAttributes(string path, out FileAttributes attributes)
    {
        attributes = default;
        if (!IsDrivePath(path) || !TryRead(path, out var live, out _)
            || ((FileAttributes)live.FileAttributes & FileAttributes.ReparsePoint) != 0
            || !LocalNtfs(path, live)) return false;
        attributes = (FileAttributes)live.FileAttributes;
        return true;
    }

    // A denied query is not evidence of absence. Stop at the first missing component
    // below the conversation, before any junction can change the volume or provider.
    internal static bool KnownMissing(string path, string conversation)
    {
        if (!IsDrivePath(path) || path.Length > LongestPlainPath || ReadFolder(conversation) is null) return false;
        for (var end = path.IndexOf('\\', conversation.Length + 1); end >= 0; end = path.IndexOf('\\', end + 1))
        {
            if (!TryRead(path[..end], out var folder, out var error))
                return error is ErrorFileNotFound or ErrorPathNotFound;
            if (!IsPlainFolder(folder)) return false;
        }
        return !TryRead(path, out _, out var lastError) && lastError is ErrorFileNotFound or ErrorPathNotFound;
    }

    private static bool IsNtfs(string path)
    {
        var volume = new char[path.Length + 2];
        var system = new char[64];
        return GetVolumePathNameW(path, volume, (uint)volume.Length)
            && GetVolumeInformationW(new string(volume).TrimEnd('\0'), 0, 0, 0, 0, 0, system, (uint)system.Length)
            && new string(system).TrimEnd('\0') == "NTFS";
    }

    private static bool HoldsLiveValues(FileInfo file)
    {
        // Asked first: an object that was never filled then fills itself with newer values, not older.
        if (!TryRead(file.FullName, out var live, out _)) return false;
        try
        {
            return file.Exists
                && file.Length == live.EndOfFile
                && file.LastWriteTimeUtc.ToFileTimeUtc() == live.LastWriteTime
                && file.CreationTimeUtc.ToFileTimeUtc() == live.CreationTime
                && (uint)file.Attributes == live.FileAttributes;
        }
        catch (ArgumentOutOfRangeException)
        {
            return false; // NTFS keeps times that no DateTime can hold; no reader but this one asks for the creation time
        }
    }

    private static bool TryRead(string path, out FileStatBasicInformation live, out int error)
    {
        live = default;
        error = 0;
        // The framework treats a name ending in a blank or a dot literally, the plain call does not.
        if (!_available || path.Length is 0 or > LongestPlainPath || path[^1] is ' ' or '.') return false;
        try
        {
            if (GetFileInformationByName(path, FileStatBasicByNameInfo, out live,
                    (uint)Marshal.SizeOf<FileStatBasicInformation>())) return true;
            error = Marshal.GetLastPInvokeError();
            return false;
        }
        catch (Exception exception) when (exception is EntryPointNotFoundException or DllNotFoundException)
        {
            _available = false; // before Windows 11 24H2: every caller takes the full query, as it always did
            return false;
        }
    }
}
