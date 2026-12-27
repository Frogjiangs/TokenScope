using System.Globalization;
using System.Text.Json;

/// <summary>Whose usage a made-up reading shows.</summary>
internal enum ReadingTruth
{
    /// <summary>The account it is stored for, as it was at that time.</summary>
    Own,
    /// <summary>That account too, but an answer from before a reset that has happened meanwhile.</summary>
    Before,
    /// <summary>Somebody else.</summary>
    Foreign
}

/// <summary>What became of the readings of many made-up strings, and what the page showed after each of them.</summary>
internal sealed class ResetScore
{
    public int Strings { get; set; }
    /// <summary>The account's own readings since the reset: all, used as soon as they came, with the next one, and in the end.</summary>
    public int Own { get; set; }
    public int OwnAtOnce { get; set; }
    public int OwnByNext { get; set; }
    public int OwnAtEnd { get; set; }
    /// <summary>Readings of somebody else under this name: all, used in the end, shown as the present one at some time.</summary>
    public int Foreign { get; set; }
    public int ForeignAtEnd { get; set; }
    public int ForeignShown { get; set; }
    /// <summary>Looks at a window after every reading, and how many of them showed its newest own reading.</summary>
    public int Looks { get; set; }
    public int Current { get; set; }
    /// <summary>Looks at an older number that did not say why.</summary>
    public int Silent { get; set; }
    /// <summary>Strings in which a window stayed behind for more than ten minutes, and the longest time in minutes.</summary>
    public int Behind { get; set; }
    public double Longest { get; set; }
    /// <summary>Strings read again by new processes, and those with another verdict then.</summary>
    public int Again { get; set; }
    public int Differs { get; set; }

    public void Add(ResetScore other)
    {
        foreach (var property in typeof(ResetScore).GetProperties().Where(p => p.PropertyType == typeof(int)))
            property.SetValue(this, (int)property.GetValue(this)! + (int)property.GetValue(other)!);
        Longest = Math.Max(Longest, other.Longest);
    }

    public override string ToString() => string.Create(CultureInfo.InvariantCulture,
        $"{Strings,6} strings | own {Own,7}: at once {Share(OwnAtOnce, Own)}, by the next {Share(OwnByNext, Own)}, in the end {Share(OwnAtEnd, Own)}"
        + $" | foreign {Foreign,6}: in the end {Share(ForeignAtEnd, Foreign)}, shown {Share(ForeignShown, Foreign)}"
        + $" | looks {Looks,7}: current {Share(Current, Looks)}, silent {Share(Silent, Looks)}"
        + $" | behind >10 min {Behind,5}, longest {Longest,6:0.0} min | again {Again}, differs {Differs}");

    private static string Share(int part, int all) =>
        all == 0 ? "     –" : (100d * part / all).ToString("0.00", CultureInfo.InvariantCulture).PadLeft(6) + "%";
}

/// <summary>
/// Plays the same made-up strings of readings against whatever rule this build has. TOKENSCOPE_RESET_SEEDS=from-to takes
/// other or more strings, and lines that begin with RESET are for adding up several runs.
/// </summary>
internal static class ResetComparison
{
    public static async Task<Dictionary<string, ResetScore>> PlayAsync(string provider, IReadOnlyList<string> themes, int each,
        Func<int, string, Task<ResetScore>> play)
    {
        var (from, to) = (1, each * themes.Count);
        var chosen = Environment.GetEnvironmentVariable("TOKENSCOPE_RESET_SEEDS")?.Split('-');
        if (chosen is [var first, var last]) (from, to) = (int.Parse(first, CultureInfo.InvariantCulture), int.Parse(last, CultureInfo.InvariantCulture));
        var scores = themes.ToDictionary(theme => theme, _ => new ResetScore());
        await Parallel.ForEachAsync(Enumerable.Range(from, to - from + 1), new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount },
            async (seed, _) =>
            {
                var theme = themes[seed % themes.Count];
                try
                {
                    var score = await play(seed, theme);
                    lock (scores) scores[theme].Add(score);
                }
                catch (Exception error)
                {
                    throw new InvalidOperationException($"{provider}, seed {seed}, {theme}: {error.Message}", error);
                }
            });
        foreach (var (theme, score) in scores)
        {
            Console.WriteLine($"  {provider} {theme,-16} {score}");
            if (chosen != null) Console.WriteLine($"RESET {provider} {theme} {JsonSerializer.Serialize(score)}");
        }
        return scores;
    }

    /// <summary>Time of one window during which its newest own reading was stored and not shown.</summary>
    public sealed class Watch
    {
        private DateTimeOffset? _since;
        private DateTimeOffset _last;
        private bool _counted;

        public void See(ResetScore score, DateTimeOffset now, DateTimeOffset newest, bool current, bool named)
        {
            // The computer was off meanwhile: nobody looked and nothing was read.
            if (now - _last > TimeSpan.FromHours(1)) _since = null;
            _last = now;
            score.Looks++;
            if (current)
            {
                score.Current++;
                _since = null;
                return;
            }
            if (!named) score.Silent++;
            var behind = (now - (_since ??= newest)).TotalMinutes;
            score.Longest = Math.Max(score.Longest, behind);
            if (behind <= 10 || _counted) return;
            _counted = true;
            score.Behind = 1;
        }
    }
}
