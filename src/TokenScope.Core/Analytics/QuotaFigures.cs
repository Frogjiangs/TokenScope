using System.Text.RegularExpressions;
using TokenScope.Core.Domain;

namespace TokenScope.Core.Analytics;

/// <summary>
/// One figure for each quota pool, from what the three readers found. The percentage is the newest one there is: the
/// balance, or if that is missing or in conflict the last reading in the history of the same pool. What was known before
/// this read is not looked at here: QuotaFigureBook does that.
/// </summary>
internal static class QuotaFigures
{
    private static readonly TimeSpan GoogleLifetime = T3Code.AntigravityObservationStore.Freshness;

    internal static readonly string[] Providers = ["openai", "anthropic", "google"];

    internal static QuotaReading Read(OverviewQuota quota, DateTimeOffset now, params string[] providers) =>
        new(providers.Length == 0 ? Providers : providers, Build(quota, now), [.. quota.CodexWindows.Select(OwnerOf).OfType<string>()
            .Select(owner => new QuotaOwner("openai", null, owner, null)).Concat(quota.Balances
                .Where(b => b.Provider != "openai" && !string.IsNullOrEmpty(b.ScopeKey))
                .Select(b => new QuotaOwner(b.Provider, b.Slot, b.Owner ?? b.ScopeKey!, b.ScopeKey))).Distinct()]);

    // Codex writes some readings without saying whose they are. One is known by another reading that is its equal.
    private static string? OwnerOf(QuotaWindowStatus w) => (w.AccountKey ?? w.VerifiedPeer?.Account) is { Length: > 0 } owner and not "local" ? owner : null;

    internal static QuotaFigure[] Build(OverviewQuota quota, DateTimeOffset now)
    {
        var found = new List<QuotaFigure>();
        var codex = quota.CodexWindows.Where(w => w.Source is QuotaSources.CodexLocalJsonl
            or QuotaSources.CodexAppServerV2 && w.WindowName is "primary" or "secondary").ToArray();
        var owners = codex.Where(w => w.AccountKey is not null).Select(w => w.AccountKey).Distinct().Count();
        foreach (var w in codex)
            if (w.WindowMinutes is > 0 and var minutes)
            {
                // Of two that disagree none is known to be right.
                var conflict = w.HasConflict || owners > 1;
                var (owner, left) = (OwnerOf(w), Math.Max(0, 100 - w.UsedPercent));
                found.Add(Of("openai", "openai", "current", minutes, null, w.Source, conflict ? null : left, w.ObservedAt,
                    w.ResetsAt, conflict ? "conflict" : w.IsLastGood && !w.IsStale ? "lost"
                        : w.Waiting is not null ? "waiting" : owner is null ? "unconfirmed" : null)
                    with { Owner = owner, SeenAt = w.ObservedAt, WindowName = w.WindowName, Named = conflict || owner is null ? null
                        : (w.AccountKey is null ? w.VerifiedPeer!.Value.At : w.ObservedAt, left, w.ResetsAt) });
            }

        // A history line and its balance must be of the very same pool of the same account.
        var lines = quota.Lines.Where(l => l.Pool is not null).ToLookup(l => (l.Provider, l.ScopeKey, l.PoolKey));
        var google = new List<string>();
        foreach (var b in quota.Balances)
        {
            if (string.IsNullOrEmpty(b.ScopeKey) || string.IsNullOrEmpty(b.PoolKey)) continue;
            // The history that is shown may begin after the last reading. The pool is there all the same.
            var line = lines[(b.Provider, b.ScopeKey, b.PoolKey)].ToArray() is [var only] ? only : null;
            if ((b.Pool ?? line?.Pool) is not { } pool || Name(b, pool, google) is not var (id, slot, minutes, part)) continue;
            var left = b.RemainingPercent ?? 100 - b.UsedPercent;
            var (at, reset) = (b.ObservedAt, b.ResetAt);
            // Google says it among the reasons, and calls the balance unavailable.
            var hold = b.State == "conflict" || b.Provider == "google" && b.Reasons.Contains("conflict") ? "conflict"
                : b.State == "inactive" && !(b.UsedPercent > 0) ? "inactive" : left is null ? "lost" : b.Provider != "anthropic" || Confirmed.Contains(b.State) ? null
                // Stale by its age, which the figure sees by itself, or because a newer reading waits that names another reset.
                : b.State != "stale" ? "unconfirmed" : b.ObservedAt + QuotaForecastV2Service.ReadingLifetime > now ? "waiting" : null;
            if (hold is "conflict" or "lost")
            {
                var last = line?.Points.LastOrDefault(p => p.UsedPercent.HasValue && p.Gap is not ("missing" or "conflict")) ?? b.Last;
                (left, at, reset) = (100 - last?.UsedPercent, last?.At, last?.ResetAt);
            }
            var seen = hold == "lost" ? null : b.ObservedAt ?? line?.Points.LastOrDefault()?.At;
            found.Add(Of(b.Provider, id, slot, minutes, part, b.Provider == "google" ? "antigravity" : "claude_native", left, at, reset, hold)
                with { Owner = b.Owner ?? b.ScopeKey, ScopeKey = b.ScopeKey, SeenAt = seen, Verdicts = b.Verdicts, Account = b.Account,
                    Reason = hold == "unconfirmed" && b.State != "unverified" ? b.State : null });
        }

        return Ordered(found.GroupBy(f => f.Id).Select(One).Select(f => f.At(now)));
    }

    internal static QuotaFigure[] Ordered(IEnumerable<QuotaFigure> figures) =>
        [.. figures.OrderBy(f => f.Provider switch { "openai" => 0, "anthropic" => 1, _ => 2 })
            .ThenBy(f => f.Slot, StringComparer.Ordinal).ThenBy(f => f.Minutes).ThenBy(f => f.Id, StringComparer.Ordinal)];

    // What a Claude pool is called when nothing or only its reset is against it, or when it has been used and does not limit
    // at the moment. Anything else means that the account, the plan or the round it belongs to has not been confirmed.
    private static readonly string[] Confirmed = ["active", "observed", "inactive", "reset_pending", "expired", "no_reset"];

    private static QuotaFigure Of(string provider, string id, string slot, int minutes, string? part, string source, double? left,
        DateTimeOffset? at, DateTimeOffset? reset, string? hold) =>
        new($"{id}.{(minutes % 1440 == 0 ? $"{minutes / 1440}d" : $"{minutes / 60}h")}{(part is null ? "" : "." + part)}",
            provider, slot, minutes, source, left is >= 0 and <= 100 ? left : null, left is null ? null : at,
            left is null ? null : at + (provider == "google" ? GoogleLifetime : QuotaForecastV2Service.ReadingLifetime),
            left is null ? null : reset, hold);

    // A pool that was renamed is there twice for a while: the one that is still read counts. Two that were read at the
    // same moment and differ cannot be told apart.
    private static QuotaFigure One(IGrouping<string, QuotaFigure> same)
    {
        var known = same.Where(f => f.Left.HasValue).ToArray();
        if (known.Length == 0) return same.First();
        var newest = known.Where(f => f.ReadAt == known.Max(k => k.ReadAt)).Distinct().ToArray();
        return newest.Length == 1 ? newest[0] : newest[0] with { Left = null, ReadAt = null, StaleAt = null, ResetsAt = null, Hold = "conflict" };
    }

    private static (string Id, string Slot, int Minutes, string? Part)? Name(OverviewBalance b, OverviewHistoryPool pool, List<string> google)
    {
        if (b.Provider == "anthropic")
        {
            if (b.Slot is not ("personal" or "school") || pool.Slot != b.Slot || pool.Scope is null) return null;
            var part = pool.Scope is "five_hour" or "weekly_all" ? null : pool.Scope.Replace("weekly_", "", StringComparison.Ordinal);
            // An account may have several of these, one for each model.
            if (part == "scoped" && Word(pool.Model) is { } model) part += "-" + model;
            return ("claude." + b.Slot, b.Slot, pool.Scope == "five_hour" ? 300 : 10080, part);
        }
        if (b.Provider != "google" || pool.WindowSeconds is not (18000 or 604800)) return null;
        var gemini = string.Equals(pool.GroupName, "Gemini Models", StringComparison.OrdinalIgnoreCase)
            || pool.GroupName is null && pool.PoolName?.StartsWith("Gemini ", StringComparison.OrdinalIgnoreCase) == true;
        if (!google.Contains(b.ScopeKey!)) google.Add(b.ScopeKey!);
        var account = google.IndexOf(b.ScopeKey!) is > 0 and var n ? $"google-{n + 1}" : "google";
        var slot = gemini ? "gemini" : "other";
        return ($"{account}.{slot}", slot, pool.WindowSeconds.Value / 60, gemini ? null : Word(pool.GroupName ?? pool.PoolName));
    }

    private static string? Word(string? name) =>
        Regex.Replace(name?.ToLowerInvariant() ?? "", "[^a-z0-9]+", "-").Trim('-') is { Length: > 0 } word ? word : null;
}
