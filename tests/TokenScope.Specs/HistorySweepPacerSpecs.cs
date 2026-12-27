using TokenScope.Core.History;

internal static class HistorySweepPacerSpecs
{
    public static Task RunAllAsync()
    {
        static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

        // The first sweep is due at once, whatever the clock reads.
        var pacer = new HistorySweepPacer();
        Expect(pacer.IsDue(S(0), sourcesActive: true) && pacer.IsDue(S(500), sourcesActive: false),
            "a pacer with no idle sweep must be due");

        // While sources are active, idle sweeps back off 10, 20, then 30 s and stay there.
        var now = S(100);
        foreach (var expected in new[] { 10, 20, 30, 30, 30, 30, 30 })
        {
            pacer.Record(now, madeProgress: false);
            Expect(pacer.Remaining(now, sourcesActive: true) == S(expected),
                $"active back-off expected {expected} s, got {pacer.Remaining(now, true).TotalSeconds}");
            Expect(!pacer.IsDue(now + S(expected - 0.5), sourcesActive: true),
                $"sweep became due before {expected} s");
            now += S(expected);
            Expect(pacer.IsDue(now, sourcesActive: true), $"sweep not due after {expected} s");
        }

        // While sources are quiet the same streak reaches 5 min.
        pacer = new HistorySweepPacer();
        now = S(0);
        foreach (var expected in new[] { 10, 20, 40, 80, 160, 300, 300 })
        {
            pacer.Record(now, madeProgress: false);
            Expect(pacer.Remaining(now, sourcesActive: false) == S(expected),
                $"quiet back-off expected {expected} s, got {pacer.Remaining(now, false).TotalSeconds}");
            now += S(expected);
        }

        // A long quiet back-off shortens to the active ceiling as soon as sources are active.
        pacer.Record(now, madeProgress: false);
        Expect(!pacer.IsDue(now + S(31), sourcesActive: false)
               && pacer.IsDue(now + S(31), sourcesActive: true),
            "active sources must cap a quiet back-off at 30 s");

        // A sweep that did work clears the streak.
        pacer.Record(now + S(40), madeProgress: true);
        Expect(pacer.IsDue(now + S(40), sourcesActive: true), "a sweep that made progress must leave the next one due");
        pacer.Record(now + S(41), madeProgress: false);
        Expect(pacer.Remaining(now + S(41), sourcesActive: true) == S(10), "the streak must restart at 10 s");

        // A discovery signal makes the sweep due at once.
        pacer.Reset();
        Expect(pacer.IsDue(now + S(41), sourcesActive: true), "reset must make the sweep due");
        pacer.Record(now + S(42), madeProgress: false);
        Expect(pacer.Remaining(now + S(42), sourcesActive: true) == S(10), "the streak must restart at 10 s after a reset");

        // The wait lengthens again when sources go quiet in the middle of a long streak.
        var streak = new HistorySweepPacer();
        for (var i = 0; i < 6; i++) streak.Record(S(0), madeProgress: false);
        Expect(streak.Remaining(S(20), sourcesActive: true) == S(10)
               && streak.Remaining(S(20), sourcesActive: false) == S(280),
            "the ceiling must follow the current source activity");

        // A backward clock reading cannot postpone a sweep.
        pacer.Record(S(1000), madeProgress: false);
        Expect(pacer.IsDue(S(900), sourcesActive: false), "a backward clock step must count as due");
        return Task.CompletedTask;
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
