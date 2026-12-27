namespace TokenScope.Core.ClaudeCode.Forecast;

/// <summary>Who was signed in to a directory at a moment, and with which plan.</summary>
internal sealed class ClaudeLogins
{
    private sealed record Login(DateTimeOffset At, bool After, ClaudeActor? Actor);

    // One directory in the order of time.
    private sealed class Stream(string instance)
    {
        private readonly Dictionary<(string, string), ClaudeIdentityLink> _current = [];
        private DateTimeOffset _visible = DateTimeOffset.MinValue;

        public List<Login> Logins { get; } = [];

        public void Add(IEnumerable<ClaudeIdentityLink> links)
        {
            foreach (var at in links.GroupBy(x => x.At).OrderBy(x => x.Key))
            {
                _visible = ClaudeSnapshot.Max(_visible, at.Max(x => x.RecordedAt));
                foreach (var row in at.Where(x => x.Action == "open"))
                    _current.TryAdd((row.AccountKey, row.OrgKey), row);
                Emit(false);
                foreach (var row in at.Where(x => x.Action == "close")) _current.Remove((row.AccountKey, row.OrgKey));
                Emit(true);

                void Emit(bool after)
                {
                    var x = _current.Count == 1 ? _current.Values.First() : null;
                    Logins.Add(new(at.Key, after, x is null ? null :
                        new(instance, x.AccountKey, x.OrgKey, x.At, _visible, x.Key, x.RecordedAt!.Value)));
                }
            }
        }
    }

    private readonly Dictionary<string, Stream> _streams = [];
    private Dictionary<string, (ClaudePlanFact Plan, DateTimeOffset? Replaced)[]> _plans = [];

    internal ClaudeLogins(IEnumerable<ClaudeIdentityLink> links, IEnumerable<ClaudePlanFact> plans)
    {
        Continue(links);
        SetPlans(plans);
    }

    /// <summary>
    /// Later logins. False when one of them is not later than all of its directory: its place is among the others, so all
    /// of them are needed again.
    /// </summary>
    internal bool Continue(IEnumerable<ClaudeIdentityLink> links)
    {
        foreach (var directory in links.GroupBy(x => x.Instance))
        {
            if (!_streams.TryGetValue(directory.Key, out var stream)) _streams.Add(directory.Key, stream = new(directory.Key));
            else if (directory.Any(x => x.At <= stream.Logins[^1].At)) return false;
            stream.Add(directory);
        }
        return true;
    }

    // A login file that was read half-written is read again under the same fetch time. The wrong plan counts until then.
    // Only a later ingestion from the same source directory returning to the unambiguous prior plan can supersede it.
    internal void SetPlans(IEnumerable<ClaudePlanFact> plans) => _plans = ResolveReplacements(
            plans,
            x => (x.AccountKey, x.OrgKey),
            x => x.At,
            x => (x.Plan, x.Tier),
            x => x.SourceChannel is null ? x.Instance : x.SourceChannel.Length == 0 ? null : x.Instance + "\0" + x.SourceChannel,
            x => x.IngestedAt ?? x.RecordedAt)
        .GroupBy(x => x.Item.Instance)
        .ToDictionary(g => g.Key, g => g.OrderBy(x => x.Item.At).ThenBy(x => x.Item.Key, StringComparer.Ordinal)
            .Select(x => (Plan: x.Item, x.Replaced)).ToArray());

    internal static IEnumerable<(T Item, DateTimeOffset? Replaced)> ResolveReplacements<T>(
        IEnumerable<T> items,
        Func<T, (string? Account, string? Org)> owner,
        Func<T, DateTimeOffset> at,
        Func<T, (string? Plan, string? Tier)> plan,
        Func<T, string?> channel,
        Func<T, DateTimeOffset?> ingested)
    {
        foreach (var account in items.GroupBy(owner))
        {
            (string Plan, string Tier)? prev = null;
            DateTimeOffset? prevReadyAt = null;
            foreach (var moment in account.GroupBy(at).OrderBy(g => g.Key))
            {
                var rows = moment.ToArray();
                var replaced = new DateTimeOffset?[rows.Length];
                if (prev is { } prior)
                {
                    for (var i = 0; i < rows.Length; i++)
                    {
                        if (plan(rows[i]) == prior) continue;
                        var xChannel = channel(rows[i]);
                        var xTime = ingested(rows[i]);
                        if (xChannel is null || xTime is null) continue;
                        DateTimeOffset? by = null;
                        for (var j = 0; j < rows.Length; j++)
                        {
                            if (i == j) continue;
                            var yTime = ingested(rows[j]);
                            if (plan(rows[j]) == prior
                                && string.Equals(channel(rows[j]), xChannel, StringComparison.Ordinal)
                                && yTime > xTime
                                && (by is null || yTime < by))
                                by = yTime;
                        }
                        if (by is { } atTime)
                            replaced[i] = prevReadyAt is { } ready && ready > atTime ? ready : atTime;
                    }
                }

                (string Plan, string Tier)? next = null;
                var ambiguous = false;
                DateTimeOffset? readyAt = null;
                for (var i = 0; i < rows.Length; i++)
                {
                    yield return (rows[i], replaced[i]);
                    if (replaced[i] is { } when)
                    {
                        if (readyAt is null || when > readyAt) readyAt = when;
                        continue;
                    }
                    var p = plan(rows[i]);
                    if (string.IsNullOrEmpty(p.Plan) || string.IsNullOrEmpty(p.Tier))
                    {
                        ambiguous = true;
                        continue;
                    }
                    var value = (p.Plan, p.Tier);
                    if (next is null) next = value;
                    else if (next != value) ambiguous = true;
                }
                prev = !ambiguous ? next : null;
                prevReadyAt = prev is not null ? readyAt : null;
            }
        }
    }

    /// <summary>Nobody will ask about a moment before this one.</summary>
    internal void Forget(DateTimeOffset before)
    {
        foreach (var stream in _streams.Values)
            if (stream.Logins.FindLastIndex(x => x.At < before) is > 0 and var last) stream.Logins.RemoveRange(0, last);
    }

    internal ClaudeActor? At(string? instance, DateTimeOffset time)
    {
        if (instance is null || !_streams.TryGetValue(instance, out var stream)) return null;
        var transitions = stream.Logins;
        var i = 0;
        var j = transitions.Count;
        while (i < j)
        {
            var m = (i + j) / 2;
            var row = transitions[m];
            if (row.At < time || row.At == time && !row.After) i = m + 1;
            else j = m;
        }
        if (i == 0 || transitions[i - 1].Actor is not { } a) return null;
        if (!_plans.TryGetValue(instance, out var profiles)) return a;
        ClaudePlanFact? plan = null;
        string? regime = null;
        var ambiguous = false;
        var available = a.Visible;
        foreach (var (p, replaced) in profiles)
        {
            if (p.At > time) break;
            if (p.At < a.Since || replaced <= time || !a.Owns(p.AccountKey, p.OrgKey)) continue;
            var change = plan is null || (p.Plan, p.Tier, p.RegimeId) != (plan.Plan, plan.Tier, plan.RegimeId);
            ambiguous = plan?.At == p.At && (ambiguous || change);
            if (change) regime = p.RegimeId ?? "profile-" + p.Key;
            plan = p;
            available = ClaudeSnapshot.Max(available, p.RecordedAt);
        }
        if (plan is null || ambiguous || plan.Plan.Length == 0 || plan.Tier.Length == 0) return a;
        return a with { Plan = plan.Plan, Tier = plan.Tier, Profile = plan.Key, Regime = regime, Visible = available };
    }
}
