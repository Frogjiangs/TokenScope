using System.Collections.Concurrent;
using System.Diagnostics;

/// <summary>
/// The histories a random spec makes up: the same handful every time, or with TS_SEEDS=from-to all of those, on
/// every processor. A long run goes on after a failure and says how many histories it has found wrong.
/// </summary>
internal static class RandomSeeds
{
    public static async Task<int> RunAsync(string what, int usual, Func<int, Task> history)
    {
        if (Environment.GetEnvironmentVariable("TS_SEEDS")?.Split('-') is not [var from, var to])
        {
            for (var seed = 1; seed <= usual; seed++) await history(seed);
            return usual;
        }
        var (first, count, done) = (int.Parse(from), int.Parse(to) - int.Parse(from) + 1, 0);
        var wrong = new ConcurrentQueue<string>();
        var clock = Stopwatch.StartNew();
        await Parallel.ForEachAsync(Enumerable.Range(first, count), new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount },
            async (seed, _) =>
            {
                try { await Task.Run(() => history(seed)); }
                catch (Exception error) { wrong.Enqueue(error.Message.Length > 1_500 ? error.Message[..1_500] : error.Message); }
                if (Interlocked.Increment(ref done) % 200 == 0)
                    Console.WriteLine($"  {what}: {done} of {count} histories, {wrong.Count} wrong, {clock.Elapsed.TotalSeconds:N0} s");
            });
        if (!wrong.IsEmpty)
            throw new InvalidOperationException($"{wrong.Count} of {count} histories are wrong.\n" + string.Join("\n", wrong.Take(8)));
        return count;
    }
}
