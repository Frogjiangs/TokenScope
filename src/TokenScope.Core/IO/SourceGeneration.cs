using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using TokenScope.Core.History;

namespace TokenScope.Core.IO;

/// <summary>
/// One on-disk generation of a source file, read from an open handle. Reuses the active
/// history reader's file identity (volume, file index, creation time), so a replaced path is
/// a new generation. The change time also catches in-place writes that restore the original
/// length and last-write time. Windows only: elsewhere, or when the file system reports no
/// change time, there is no answer and callers must not treat the file as unchanged.
/// </summary>
internal readonly record struct SourceGeneration(long Length, long LastWriteTime, long ChangeTime, string Identity)
{
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct FileBasicInformation
    {
        [FieldOffset(16)] public long LastWriteTime;
        [FieldOffset(24)] public long ChangeTime;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(
        SafeFileHandle handle,
        int informationClass,
        out FileBasicInformation information,
        uint size);

    internal static SourceGeneration? TryRead(string path)
    {
        try
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return TryRead(handle);
        }
        catch (Exception e) when (SourcePathStatusRegistry.IsRecoverableSourceException(e))
        {
            return null;
        }
    }

    internal static SourceGeneration? TryRead(SafeFileHandle handle)
    {
        const int fileBasicInfo = 0;
        try
        {
            if (!OperatingSystem.IsWindows() || !GetFileInformationByHandleEx(
                    handle, fileBasicInfo, out var times, (uint)Marshal.SizeOf<FileBasicInformation>())
                || times.ChangeTime <= 0)
                return null;
            return new(RandomAccess.GetLength(handle), times.LastWriteTime, times.ChangeTime,
                ActivePrefixRead.ReadIdentity(handle));
        }
        catch (Exception e) when (SourcePathStatusRegistry.IsRecoverableSourceException(e) || e is NotSupportedException)
        {
            return null;
        }
    }
}
