using TokenScope.Core.Analytics.Joint;
using TokenScope.Core.ClaudeCode.Forecast;
using static TokenScope.Core.ClaudeCode.Calibration.ClaudeCalibrationStore;
using static TokenScope.Core.ClaudeCode.Calibration.ClaudePartition;

namespace TokenScope.Core.ClaudeCode.Calibration;

internal static class ClaudeCalibrationSpans
{
    internal static JointInterval Difference(ClaudeEndpoint a, ClaudeEndpoint b)
    {
        var delta = (double)((decimal)b.Used - (decimal)a.Used);
        if (a.Exact && b.Exact) return new(delta, delta);
        if (a.Reading.Source == "S1" && b.Reading.Source == "S1" &&
            a.Reading.Family == b.Reading.Family && a.Reading.Step == b.Reading.Step)
        {
            var step = a.Reading.Step ?? a.Factor;
            return new(Math.Max(0, delta - step), delta + step);
        }
        return new(Math.Max(0, b.Low - a.High), b.High - a.Low);
    }

    internal static bool Visible(ClaudePoolSlice p) =>
        p.Readings.All(r => r.At <= p.T && r.VisibleAt <= p.K) &&
        p.Calls.All(x => x.At <= p.T && x.RecordedAt <= p.K && x.VisibleAt <= p.K &&
            (x.Price is null || x.Price.RecordedAt <= p.K && x.Price.EffectiveAt <= x.At)) &&
        p.Evidence.All(e => e.At <= p.T && e.RecordedAt <= p.K);

    private static ClaudeDebit Redacted(ClaudeDebit x) => x with
    {
        OwnerKey = x.OwnerKey is null ? null : Key("owner", x.OwnerKey),
        Price = x.Price is null ? null : x.Price with { Url = null }
    };
    private static ClaudeMeterEvidence Redacted(ClaudeMeterEvidence x) =>
        x with { Instance = Key("instance", x.Instance) };

    // Each window closure and issuance is self contained. A block retains
    // incremental facts and links to its predecessor, not a rotating log.
    internal static ClaudeConstraintPack Pack(ClaudePoolSlice p)
    {
        // The pool assembler supplies the full same-limit evidence stream,
        // including receipts for *other* resets. Keep only this window's keys.
        var ids = p.Readings.Select(r => r.Key).Concat(p.Gaps.Select(g => g.Key))
            .Concat(p.Calls.Select(c => c.Key)).ToHashSet(StringComparer.Ordinal);
        var own = p.Evidence.Where(e => ids.Contains(e.Target) ||
                e.Kind == "independent_debit" && e.Start >= p.Id.Start && e.End <= p.Id.Reset &&
                e.LimitId == p.Id.LimitId && e.UsageKeys.All(ids.Contains))
            .OrderBy(e => e.Key, StringComparer.Ordinal).Select(Redacted).ToArray();
        return new(p.Id, p.Readings, p.Calls.Select(Redacted).ToArray(), p.Gaps, own,
            p.Segments, p.Pairs, null);
    }

    internal static IEnumerable<ClaudeSpan> Capture(ClaudePoolSlice p)
    {
        var levels = p.Readings.OrderBy(r => r.EffectiveAt).ThenBy(r => r.Key, StringComparer.Ordinal).ToArray();
        var calls = p.Calls.OrderBy(x => x.At).ThenBy(x => x.Key, StringComparer.Ordinal).ToArray();
        int cursor = 0;
        string? previous = null;
        for (var i = 1; i < levels.Length; i++)
        {
            var a = levels[i - 1];
            var b = levels[i];
            var from = cursor;
            while (cursor < calls.Length && calls[cursor].At <= b.EffectiveAt) cursor++;
            var endpoints = new[] { a, b };
            var entries = calls[from..cursor].Select(Redacted).ToArray();
            var gaps = p.Gaps.Where(g => g.Latest > a.EffectiveAt && g.Earliest <= b.EffectiveAt).ToArray();
            var evidence = p.Evidence.Where(e => e.Target == a.Key || e.Target == b.Key)
                .Select(Redacted).ToArray();
            var pairs = p.Pairs.Where(pair => pair.EndKey == b.Key).ToArray();
            var pack = new ClaudeConstraintPack(p.Id, endpoints, entries, gaps, evidence, [], pairs, previous);
            var block = Make(p, "block", a, b, pack);
            previous = block.Id;
            yield return block;
        }
        if (p.IsClosed)
            yield return Make(p, "window", levels.FirstOrDefault(), levels.LastOrDefault(), Pack(p));
    }

    private static ClaudeSpan Make(ClaudePoolSlice p, string kind, ClaudeEndpoint? a, ClaudeEndpoint? b,
        ClaudeConstraintPack pack)
    {
        var window = kind == "window";
        var through = window ? p.Id.Reset : b!.EffectiveAt;
        var start = window ? p.Id.Start : a!.EffectiveAt;
        var use = pack.Responses.Where(c => c.Possible && (window ? c.At >= start && c.At < through :
            c.At > start && c.At <= through)).ToArray();
        var parts = use.GroupBy(c => (c.Model, c.Tier)).OrderBy(g => g.Key.Model, StringComparer.Ordinal)
            .ThenBy(g => g.Key.Tier, StringComparer.Ordinal)
            .Select(g => new ClaudePart(g.Key.Model, g.Key.Tier, g.Sum(x => x.Parts.Total),
                g.All(x => x.Confirmed) ? g.Sum(x => x.Units!.Value) : null)).ToArray();
        var quality = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var g in pack.Gaps) quality.Add(g.Kind);
        if (a is null || b is null) quality.Add("no_official_readings");
        if (a?.Proven != true || b?.Proven != true) quality.Add("unresolved_clock");
        if (a?.Censored == true || b?.Censored == true) quality.Add("censored");
        if (use.Any(c => !c.Required)) quality.Add("route_unverified");
        if (use.Any(c => c.Units is null)) quality.Add("unpriced");
        if (use.Any(c => c.Tier == "unknown")) quality.Add("unknown_tier");
        var versions = Versions(pack.Responses);
        var available = pack.Readings.Select(r => r.VisibleAt).Concat(pack.Responses.Select(c => c.VisibleAt))
            .Concat(pack.Evidence.Select(e => e.RecordedAt!.Value)).Append(through).Max();
        var sources = pack.Readings.Select(r => r.Key).Concat(pack.Responses.Select(c => c.Key))
            .Concat(pack.Gaps.Select(g => g.Key)).Concat(pack.Evidence.Select(e => e.Key))
            .Concat(pack.Segments.Select(s => s.SourceKey)).Distinct().Order(StringComparer.Ordinal).ToArray();
        // SourceKey includes request T/K. Preserve it in the saved snapshot,
        // but only a changed constraint packet can start a new revision.
        var version = Key(pack with { Segments = pack.Segments.Select(s => s with { SourceKey = "" }).ToArray() });
        return new(Record(p.Id, kind, a?.Key, b?.Key), Stream(p.Id), p.Id.Regime, p.WindowKey, kind,
            p.Id.AccountKey, p.Id.Plan, p.Id.LimitId, p.Id.Reset, start, through, a?.Used, b?.Used,
            b?.Used - a?.Used, parts.Length > 0 && parts.All(x => x.Units.HasValue) ? parts.Sum(x => x.Units) : null,
            a is not null && b is not null && b.Used >= a.Used ? Difference(a, b) : null,
            parts, quality.ToArray(), versions, sources, "effective_bracket_v036", a?.Key, b?.Key, available, pack, version);
    }

    internal static string[] Versions(IEnumerable<ClaudeDebit> rows) => rows.Where(x => x.Possible)
        .Select(x => x.PriceVersion).OfType<string>().Distinct().Order(StringComparer.Ordinal).ToArray();
}
