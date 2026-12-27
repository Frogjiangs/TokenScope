using TokenScope.Core.Monitoring;

internal static class ProcessCpuLimitSpecs
{
    public static Task RunAllAsync()
    {
        Expect(ProcessCpuLimit.MaskFor(4, 0xFFFFF) == 0xF0000, "four of twenty must be the last four processors");
        Expect(ProcessCpuLimit.MaskFor(1, 0b11) == 0b10, "one of two must be the last processor");
        Expect(ProcessCpuLimit.MaskFor(0, 0xFFFFF) == 0 && ProcessCpuLimit.MaskFor(-3, 0xFFFFF) == 0,
            "zero or less means no limit");
        Expect(ProcessCpuLimit.MaskFor(20, 0xFFFFF) == 0 && ProcessCpuLimit.MaskFor(32, 0xFFFFF) == 0,
            "a limit at or above the allowed processors means no limit");
        Expect(ProcessCpuLimit.MaskFor(4, 0) == 0, "an empty mask means no limit");
        // A process already confined to processors 8-15 stays inside that range.
        Expect(ProcessCpuLimit.MaskFor(4, 0xFF00) == 0xF000, "an existing restriction must be respected");
        Expect(ProcessCpuLimit.MaskFor(2, 0b1010_0101) == 0b1010_0000, "gaps in the mask are skipped");
        Expect(ProcessCpuLimit.MaskFor(63, -1) == unchecked((long)0xFFFFFFFFFFFFFFFE), "sixty-three of sixty-four");
        Expect(ProcessCpuLimit.StartUnlimited(static () => 7) == 7, "a launch without an active limit just runs");
        return Task.CompletedTask;
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
