using TokenScope.Core.Domain;
using Band = TokenScope.Core.ClaudeCode.Forecast.ClaudeBand;

namespace TokenScope.Core.ClaudeCode.Forecast;

internal sealed class ClaudeForecastEngine : IClaudeForecastEngine
{
    // This is a computation switch only. Every charge still participates in
    // the outer LP, the price extrema and both velocity bounds.
    private const int EnumerationLimit = 64;
    private readonly bool _forceOuter;
    public ClaudeForecastEngine() { }
    internal ClaudeForecastEngine(bool forceOuter) => _forceOuter = forceOuter;

    public ClaudeForecastRun Evaluate(ClaudeForecastInput input, CancellationToken cancellationToken = default)
    {
        var snap = new ClaudeSnapshot(input, cancellationToken);
        var accounts = new List<ClaudeForecastAccount>();
        var evidence = new List<ClaudePoolSlice>();
        foreach (var person in snap.People)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var actor = person.Actor;
            var charges = snap.Calls.Where(x => x.Account is null || x.Account == actor.Account).ToArray();
            var clusters = ClaudePools.Clusters(snap, actor);
            var latest = clusters.GroupBy(p => p.Id.LimitId)
                .Select(g => g.Last()).ToArray();
            var active = latest.Select(p => p.Id.WindowKey).ToHashSet(StringComparer.Ordinal);
            var models = charges.Where(x => x.Account == actor.Account && !x.Conflict).Select(x => x.Model)
                .Concat(latest.SelectMany(x => x.Id.Members)).Distinct().Order(StringComparer.Ordinal).ToArray();

            ClaudePool Build(ClaudeCluster cluster, ClaudeCharge[] rows, bool solve)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var columns = models.Where(cluster.Accepts).Concat(rows.Where(r => cluster.Accepts(r.Model) &&
                    r.Account == actor.Account && r.Org == actor.Org).Select(r => r.Column))
                    .Distinct().Order(StringComparer.Ordinal).ToArray();
                return ClaudePools.Build(snap, cluster, rows, columns, null, solve);
            }
            var history = clusters.Select(p => Build(p, charges, active.Contains(p.Id.WindowKey))).ToArray();
            var current = history.Where(x => active.Contains(x.Key)).ToArray();
            var axes = current.Any(x => x.Active)
                ? charges.Where(x => actor.Owns(x.Account, x.Org) && x.Claims.Length > 1 && !x.Conflict &&
                    current.Any(p => p.Active && p.Cluster.Accepts(x.Model))).ToArray()
                : [];
            var count = 1;
            var coupled = false;
            foreach (var x in axes)
            {
                count = Math.Min(EnumerationLimit + 1, count * x.Claims.Length);
                coupled |= x.Claims.Any(b => b.Id.Contains(':'));
            }
            var exact = count > 1 && count <= EnumerationLimit && !_forceOuter;
            var primary = ClaudeProjection.World(snap, actor, models, current, charges, "observed", count > 1 && !exact);
            var alternatives = new List<ClaudeWorld>();
            if (count > 1)
            {
                var last = axes.ToDictionary(x => x.Key, x => x.Claims.Length - 1, StringComparer.Ordinal);
                foreach (var ordinal in Enumerable.Range(0, exact ? count : 2))
                {
                    // Keep the all-out and all-in scenarios first. The remaining
                    // mixed assignments, not these two display rows, cover the extrema.
                    var index = ordinal == 0 ? 0 : ordinal == 1 ? count - 1 : ordinal - 1;
                    var assignment = new Dictionary<string, int>(StringComparer.Ordinal);
                    foreach (var key in axes)
                    {
                        assignment[key.Key] = ordinal == 1 ? last[key.Key] : index % key.Claims.Length;
                        index /= key.Claims.Length;
                    }
                    var selected = charges.Select(x =>
                    {
                        if (!assignment.TryGetValue(x.Key, out var i)) return x;
                        var claim = x.Claims[i];
                        return x with { Claims = [claim], Payment = claim.Payment };
                    }).ToArray();
                    var branch = latest.Select(p => Build(p, selected, true)).ToArray();
                    var tag = coupled ? $"joint_claim_{ordinal + 1}" : ordinal switch
                    {
                        0 => "confirmed_only", 1 => "all_unverified_included", _ => $"mixed_{ordinal - 1}"
                    };
                    alternatives.Add(ClaudeProjection.World(snap, actor, models, branch, selected, tag, false));
                }
            }

            var builder = new ClaudeResponseBuilder(snap, person, charges, history, primary, alternatives.ToArray(),
                exact, coupled, axes.Length);
            accounts.Add(builder.Render());
            foreach (var p in history) evidence.Add(p.Slice with { Display = builder.Display(p) });
        }
        return new(new(snap.T, snap.K, snap.K > snap.T ? "retrospective" : "as_of", accounts, snap.Bridges), evidence);
    }
}
