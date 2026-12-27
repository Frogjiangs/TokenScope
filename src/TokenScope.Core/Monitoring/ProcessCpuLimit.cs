using System.Diagnostics;
using System.Numerics;

namespace TokenScope.Core.Monitoring;

/// <summary>
/// Confines this process to the last few logical processors it is allowed to use, so a runaway loop
/// can never take the whole machine. On hybrid CPUs the last processors are usually the efficiency
/// cores, which also keeps the performance cores free for whatever the user is doing. A child
/// process inherits the limit unless it is started through <see cref="StartUnlimited{T}"/>.
/// </summary>
public static class ProcessCpuLimit
{
    private static readonly object Gate = new();
    private static long _original;
    private static long _limited;

    /// <summary>
    /// The highest <paramref name="logicalProcessors"/> processors of <paramref name="currentMask"/>,
    /// or 0 when no limit applies.
    /// </summary>
    public static long MaskFor(int logicalProcessors, long currentMask)
    {
        if (logicalProcessors <= 0 || logicalProcessors >= BitOperations.PopCount((ulong)currentMask))
        {
            return 0;
        }

        long mask = 0;
        var taken = 0;
        for (var index = 63; index >= 0 && taken < logicalProcessors; index--)
        {
            if ((currentMask & (1L << index)) != 0)
            {
                mask |= 1L << index;
                taken++;
            }
        }

        return mask;
    }

    /// <summary>False only when a limit was requested and the system refused it.</summary>
    public static bool TryApply(int logicalProcessors, out string? error)
    {
        error = null;
        if (!OperatingSystem.IsWindows())
        {
            return true;
        }

        try
        {
            using var process = Process.GetCurrentProcess();
            lock (Gate)
            {
                var current = _limited == 0 ? (long)process.ProcessorAffinity : _original;
                var mask = MaskFor(logicalProcessors, current);
                if (mask == 0)
                {
                    return true;
                }

                process.ProcessorAffinity = (nint)mask;
                _original = current;
                _limited = mask;
            }

            return true;
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception
                                              or InvalidOperationException or NotSupportedException)
        {
            error = exception.GetType().Name + ": " + exception.Message;
            return false;
        }
    }

    /// <summary>
    /// Runs a process launch without the limit, for programs that are the user's own and merely
    /// opened from here, such as the browser. The limit is restored before this returns.
    /// </summary>
    public static T StartUnlimited<T>(Func<T> start)
    {
        ArgumentNullException.ThrowIfNull(start);
        lock (Gate)
        {
            if (_limited == 0 || !OperatingSystem.IsWindows())
            {
                return start();
            }

            using var process = Process.GetCurrentProcess();
            try
            {
                process.ProcessorAffinity = (nint)_original;
            }
            catch (Exception exception) when (exception is System.ComponentModel.Win32Exception
                                                  or InvalidOperationException)
            {
                return start();
            }

            try
            {
                return start();
            }
            finally
            {
                try
                {
                    process.ProcessorAffinity = (nint)_limited;
                }
                catch (Exception exception) when (exception is System.ComponentModel.Win32Exception
                                                      or InvalidOperationException)
                {
                }
            }
        }
    }
}
