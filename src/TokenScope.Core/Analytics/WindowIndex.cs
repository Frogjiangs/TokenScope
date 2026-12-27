using TokenScope.Core.Domain;

namespace TokenScope.Core.Analytics;

/// <summary>Prefix sums answer event and hourly questions without revisiting every response per forecast.</summary>
internal sealed class WindowIndex
{
    internal readonly record struct Mix(long Tokens, double Units, int Unknown)
    {
        public static Mix operator -(Mix a, Mix b) =>
            new(a.Tokens - b.Tokens, a.Units - b.Units, a.Unknown - b.Unknown);
    }

    internal sealed class UsageSlice(Dictionary<string, Mix> models, DateTimeOffset? availableAt = null,
        bool complete = true)
    {
        public Dictionary<string, Mix> Models => models;
        // Charged only: latest call evidence, not the observation clock.
        public DateTimeOffset? AvailableAt => availableAt;
        public long Tokens => models.Values.Sum(x => x.Tokens);
        public bool Known => complete && models.Values.All(x => x.Unknown == 0);
        public double Units => models.Values.Sum(x => x.Units);
    }

    private sealed class Prefix
    {
        private readonly List<long> _times = [];
        private readonly List<Mix> _sums = [new(0, 0, 0)];

        public void Add(PricedCall c)
        {
            _times.Add(c.Call.At.UtcTicks);
            var prior = _sums[^1];
            _sums.Add(new(prior.Tokens + c.Call.Tokens, prior.Units + (c.Included ?? 0),
                prior.Unknown + (c.Included.HasValue ? 0 : 1)));
        }

        public Mix Through(DateTimeOffset? t)
        {
            if (t is null) return default;
            var i = _times.BinarySearch(t.Value.UtcTicks);
            if (i < 0) i = ~i;
            else while (i < _times.Count && _times[i] <= t.Value.UtcTicks) i++;
            return _sums[i];
        }
    }

    private readonly Dictionary<string, Prefix> _prefixes = [];
    private readonly record struct JumpPart(string Model, string Tier, long Tokens, double Units,
        int Unknown, DateTimeOffset AvailableAt);
    private readonly Dictionary<RulerJump, JumpPart[]> _perJump = [];

    public WindowIndex(QuotaRuler window)
    {
        foreach (var c in window.Calls)
        {
            if (!_prefixes.TryGetValue(c.Call.Model, out var prefix))
                _prefixes[c.Call.Model] = prefix = new();
            prefix.Add(c);
        }
        foreach (var jump in window.Jumps)
            _perJump[jump] = jump.Debits
                .GroupBy(c => (c.Call.Model, c.Call.Tier))
                .Select(g => new JumpPart(g.Key.Model, g.Key.Tier,
                    g.Sum(c => c.Call.Tokens), g.Sum(c => c.Included ?? 0),
                    g.Count(c => c.Included is null), g.Max(c => QuotaEvidenceClock.Seen(c.Call)))).ToArray();
    }

    public UsageSlice Usage(DateTimeOffset? after, DateTimeOffset end)
    {
        var parts = new Dictionary<string, Mix>();
        foreach (var (model, prefix) in _prefixes)
        {
            var mix = prefix.Through(end) - prefix.Through(after);
            if (mix.Tokens > 0) parts[model] = mix;
        }
        return new(parts);
    }

    // An occurrence interval and a quota label need not cover the same
    // responses. Use the ruler's exact jump membership for the latter.
    public UsageSlice Charged(IEnumerable<RulerJump> jumps)
    {
        var models = new Dictionary<string, Mix>();
        DateTimeOffset? available = null;
        var complete = true;
        foreach (var jump in jumps)
        {
            complete &= jump.Reason is null;
            foreach (var part in _perJump[jump])
            {
                var old = models.GetValueOrDefault(part.Model);
                models[part.Model] = new(old.Tokens + part.Tokens, old.Units + part.Units, old.Unknown + part.Unknown);
                if (available is null || part.AvailableAt > available) available = part.AvailableAt;
            }
        }
        return new(models, available, complete);
    }

    public MeterPart[] Parts(IEnumerable<RulerJump> jumps) => jumps.SelectMany(j => _perJump[j])
        .GroupBy(x => (x.Model, x.Tier))
        .Select(g => new MeterPart(g.Key.Model, g.Key.Tier, g.Sum(x => x.Tokens), g.Sum(x => x.Units)))
        .OrderBy(x => x.Model, StringComparer.Ordinal).ThenBy(x => x.Tier, StringComparer.Ordinal).ToArray();

    public Dictionary<string, double> Exposure(IEnumerable<RulerJump> jumps)
    {
        var totals = new Dictionary<string, double>();
        foreach (var jump in jumps)
            foreach (var part in _perJump[jump])
                totals[part.Model] = totals.GetValueOrDefault(part.Model) + part.Units;
        return totals;
    }
}
