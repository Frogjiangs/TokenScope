using TokenScope.Core.Domain;

// Holds an estimate against what an OpenAiMeterWorld knows. The code under test only appears as a function, so that any
// version of it can be judged by the same rules.
internal static class OpenAiMeterJudge
{
    // Earlier: the figures are said to be those of an earlier round.
    internal readonly record struct Quote(decimal? RoundUsd, decimal? UsdPerMillion, bool Earlier)
    {
        internal bool Given => RoundUsd > 0 && UsdPerMillion > 0;
        internal double Tokens => (double)(RoundUsd!.Value / UsdPerMillion!.Value) * 1e6;
    }
    internal delegate (Quote Astra, Quote Sol) Engine(ForecastInput input, ForecastWindow window, DateTimeOffset at);

    internal static readonly string[] Faults =
    [
        "other rounds stand in without a word",          // this round alone gives no figure, yet one is shown as its own
        "other rounds change this round's figure",       // it would be another one without them
        "another account changes the figure",
        "contradicted calls are in the price",
        "own calls are missing from the price",
        "priced from traces",                            // this model moved the meter by less than one point
        "not what the earlier round alone says",
        "none, though this round alone has one",
        "none, though an earlier round has one"
    ];

    internal sealed class Tally
    {
        internal int Worlds, Cases, Own, Earlier, None;
        internal readonly int[] Wrong = new int[Faults.Length];
        internal readonly (int Seed, DateTimeOffset At, string Text)?[] First = new (int, DateTimeOffset, string)?[Faults.Length];
        // Relative errors of the whole round in Tokens and in dollars against the allowance the meter really had.
        internal readonly List<double> OwnTokens = [], OwnUsd = [], EarlierTokens = [];

        internal void Fault(int kind, int seed, DateTimeOffset at, string model, OpenAiMeterWorld world, string detail)
        {
            Wrong[kind]++;
            First[kind] ??= (seed, at, $"seed {seed} {at:MM-dd HH:mm:ss.fff} {model}: {detail} [{string.Join(", ", world.Weather)}]");
        }

        internal void Add(Tally other)
        {
            Worlds += other.Worlds; Cases += other.Cases; Own += other.Own; Earlier += other.Earlier; None += other.None;
            for (int i = 0; i < Wrong.Length; i++) { Wrong[i] += other.Wrong[i]; First[i] ??= other.First[i]; }
            OwnTokens.AddRange(other.OwnTokens); OwnUsd.AddRange(other.OwnUsd); EarlierTokens.AddRange(other.EarlierTokens);
        }

        internal static double At(List<double> values, double share)
        {
            if (values.Count == 0) return double.NaN;
            var sorted = values.Select(Math.Abs).Order().ToArray();
            return sorted[Math.Min(sorted.Length - 1, (int)(share * sorted.Length))];
        }
    }

    private static bool Near(decimal? a, decimal? b) =>
        a is { } x ? b is { } y && Math.Abs(x - y) <= 1e-9m * Math.Abs(y) : b is null;
    private static bool Same(Quote a, Quote b) => Near(a.RoundUsd, b.RoundUsd) && Near(a.UsdPerMillion, b.UsdPerMillion);
    private static string Show(Quote q) => q.Given ? $"${q.RoundUsd:F2} at ${q.UsdPerMillion:F4}/M{(q.Earlier ? " (earlier)" : "")}" : "none";

    internal static void Judge(int seed, Engine engine, Tally tally)
    {
        var world = new OpenAiMeterWorld(seed);
        tally.Worlds++;
        foreach (var at in world.Moments)
        {
            var (lead, tag) = world.Lead(at);
            if (lead is null || lead.Reset <= at || tag.Kind != OpenAiMeterWorld.Kind.Proven) continue;
            // An earlier round counts whole, however old it is.
            var since = DateTimeOffset.MinValue;
            var window = OpenAiMeterWorld.Window(lead);
            var input = world.Input(at);
            var got = engine(input, window, at);
            var alone = engine(world.Alone(tag.Round, tag.Plan, at, since), window, at);
            var single = engine(input with { Readings = [.. input.Readings.Where(r => r.Account != OpenAiMeterWorld.Stranger)],
                Calls = [.. input.Calls.Where(c => c.Account != OpenAiMeterWorld.Stranger)] }, window, at);
            foreach (var model in new[] { OpenAiMeterWorld.Astra, OpenAiMeterWorld.Sol })
            {
                Quote Of((Quote Astra, Quote Sol) x) => model == OpenAiMeterWorld.Astra ? x.Astra : x.Sol;
                Quote mine = Of(got), own = Of(alone);
                tally.Cases++;
                void Fault(int kind, string detail) => tally.Fault(kind, seed, at, model, world, detail);
                if (!Same(mine, Of(single))) Fault(2, $"{Show(mine)}, without the other account {Show(Of(single))}");
                if (mine.Given && !mine.Earlier)
                {
                    tally.Own++;
                    var right = world.Right(model, tag.Round, tag.Plan, at, since);
                    if (!own.Given || own.Earlier)
                        Fault(0, $"{Show(mine)}, this round alone {Show(own)}, truth {right?.UsdPerMillion:F4}/M and ${right?.RoundUsd:F2}");
                    else
                    {
                        if (!Same(mine, own)) Fault(1, $"{Show(mine)}, this round alone {Show(own)}");
                        if (!Near(own.UsdPerMillion, right?.UsdPerMillion))
                        {
                            var all = world.Right(model, tag.Round, tag.Plan, at, since, doubted: true);
                            var with = all is { } a && right is { } r && a.UsdPerMillion != r.UsdPerMillion
                                && Math.Abs(own.UsdPerMillion!.Value - a.UsdPerMillion) < Math.Abs(own.UsdPerMillion.Value - r.UsdPerMillion);
                            Fault(with ? 3 : 4, $"{Show(own)}, its own {right?.Calls} calls make {right?.UsdPerMillion:F4}/M");
                        }
                    }
                    if (!(right?.Points >= 1)) Fault(5, $"{Show(mine)} from {right?.Points:F3} points in {right?.Calls} calls");
                    if (right is { } truth)
                    {
                        tally.OwnTokens.Add(mine.Tokens / truth.RoundTokens - 1);
                        tally.OwnUsd.Add((double)mine.RoundUsd!.Value / truth.RoundUsd - 1);
                    }
                    continue;
                }
                // The latest earlier stretch under the same plan that has a figure of its own.
                Quote past = default;
                OpenAiMeterWorld.Answer? was = null;
                foreach (var (k, p, last) in world.Before(tag.Round, tag.Plan, at, since))
                {
                    if (last.Plan != lead.Plan) continue;
                    // Seen from its last row. The reading of a call can arrive later than the call, and the one before it can
                    // name an end that has passed by then.
                    var then = world.Alone(k, p, at, since);
                    var end = then.Calls.Select(c => c.At).Append(last.At).Max();
                    past = Of(engine(then, OpenAiMeterWorld.Window(last.Reset > end ? last : last with { Reset = end.AddSeconds(1) }), end));
                    if (!past.Given || past.Earlier) continue;
                    was = world.Right(model, k, p, at, since);
                    break;
                }
                if (past.Earlier) past = default;
                if (mine.Given)
                {
                    tally.Earlier++;
                    if (!Same(mine, past)) Fault(6, $"{Show(mine)}, that round alone {Show(past)}");
                    if (was is { } truth) tally.EarlierTokens.Add(mine.Tokens / truth.RoundTokens - 1);
                    if (own.Given && !own.Earlier) Fault(7, $"{Show(mine)}, this round alone {Show(own)}");
                    continue;
                }
                tally.None++;
                if (own.Given && !own.Earlier) Fault(7, $"none, this round alone {Show(own)}");
                else if (past.Given) Fault(8, $"none, an earlier round {Show(past)}");
            }
        }
    }

    internal static Tally Run(int first, int count, Engine engine)
    {
        var total = new Tally();
        Parallel.For(first, first + count, () => new Tally(), (seed, _, tally) => { Judge(seed, engine, tally); return tally; },
            tally => { lock (total) total.Add(tally); });
        return total;
    }
}
