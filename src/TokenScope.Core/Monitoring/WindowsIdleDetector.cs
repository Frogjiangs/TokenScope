using System.Runtime.InteropServices;

namespace TokenScope.Core.Monitoring;

public static class WindowsIdleDetector
{
    public static bool IsIdle(TimeSpan minimumIdle)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        var input = new LastInputInfo
        {
            Size = (uint)Marshal.SizeOf<LastInputInfo>()
        };
        if (!GetLastInputInfo(ref input))
        {
            return false;
        }

        var elapsedMilliseconds = unchecked((uint)Environment.TickCount - input.TickCount);
        return elapsedMilliseconds >= Math.Max(0, minimumIdle.TotalMilliseconds);
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLastInputInfo(ref LastInputInfo input);

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint Size;
        public uint TickCount;
    }
}
