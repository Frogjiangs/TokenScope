using Microsoft.Data.Sqlite;
using TokenScope.Core.Hosting;
using TokenScope.Core.T3Code;

/// <summary>
/// Antigravity shows the newest cache of an instance as it is and asks no older reading. So an early reset counts with
/// its first reading, whatever happens to the reset time. This only keeps it that way; nothing had to be changed.
/// </summary>
internal static class AntigravityEarlyResetSpecs
{
    public static Task RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("ts-ag-reset-");
        try
        {
            var tracker = new SnapshotRevisionTracker("ag-reset");
            var store = new AntigravityObservationStore(root.FullName, tracker);
            var slot = AntigravityObservationStore.SourceSlot(root.FullName);
            var t0 = DateTimeOffset.UtcNow.AddHours(-3);
            var five = new AgPoolIdentity("Gemini", "Shared", 18000);
            var week = five with { Seconds = 604800 };

            AgCacheInstance Cache(string id, double minutes, double fiveUsed, DateTimeOffset fiveEnds, double weekUsed, DateTimeOffset weekEnds) =>
                new(id, t0.AddMinutes(minutes), [new AgCacheWindow(five, fiveUsed, fiveEnds), new AgCacheWindow(week, weekUsed, weekEnds)], []);
            void Poll(params AgCacheInstance[] instances) => store.Apply(new([new(slot, null, instances)], []), default);
            string Shown(double minutes)
            {
                var now = t0.AddMinutes(minutes);
                using var snapshot = store.OpenSnapshot(tracker);
                return string.Join(" ", snapshot.Project(now, now.AddDays(-1), now, null, default, out _).Instances.Select(i =>
                    string.Join("/", i.Pools.OrderBy(p => p.WindowSeconds).Select(p => p.Current is { } c ? $"{c.UsedPercent}" : "-"))));
            }

            var (ends, weekEnds) = (t0.AddHours(3), t0.AddDays(2));
            Poll(Cache("a", 0, 70, ends, 40, weekEnds), Cache("b", 0, 11, ends, 12, weekEnds));
            Expect(Shown(1) == "70/40 11/12", "The readings before the reset: " + Shown(1));

            // Both windows start again and end at another time than announced.
            Poll(Cache("a", 5, 0, t0.AddMinutes(5).AddHours(5), 0, t0.AddMinutes(5).AddDays(7)), Cache("b", 5, 12, ends, 12, weekEnds));
            Expect(Shown(6) == "0/0 12/12", "The first reading after an early reset is not the current one: " + Shown(6));
            // The five-hour window alone, later without a new end, and a schedule that moves although nothing was given back.
            Poll(Cache("a", 10, 33, t0.AddMinutes(5).AddHours(5), 9, t0.AddMinutes(5).AddDays(7)));
            Poll(Cache("a", 15, 0, t0.AddMinutes(15).AddHours(5), 9, t0.AddMinutes(5).AddDays(7)));
            Expect(Shown(16) == "0/9", "An early five-hour reset waits: " + Shown(16));
            Poll(Cache("a", 20, 0, t0.AddMinutes(15).AddHours(5), 0, t0.AddMinutes(5).AddDays(7)));
            Expect(Shown(21) == "0/0", "A reset without a new end waits: " + Shown(21));
            Poll(Cache("a", 25, 4, t0.AddMinutes(15).AddHours(5), 6, t0.AddDays(4)));
            Expect(Shown(26) == "4/6", "A moved schedule waits: " + Shown(26));

            // A new process reads the same cache again.
            store = new AntigravityObservationStore(root.FullName, tracker);
            Poll(Cache("a", 25, 4, t0.AddMinutes(15).AddHours(5), 6, t0.AddDays(4)));
            Expect(Shown(26) == "4/6", "A restart shows something else: " + Shown(26));
            return Task.CompletedTask;
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
