using TokenScope.Core.Domain;

namespace TokenScope.Core.Analytics;

internal static class QuickLookProjector
{
    // The usage is counted up to `at`. The quota is read after it, and may be newer.
    internal static QuickLookSnapshot Build(OverviewQuota quota, OverviewPeriod? today, DateTimeOffset at, TimeZoneInfo zone,
        DateTimeOffset? quotaReadAt = null)
    {
        var now = quotaReadAt ?? at;
        List<QuickLookRow> rows = [];
        var codex = quota.CodexWindows.Where(w => w.Source is QuotaSources.CodexLocalJsonl
            or QuotaSources.CodexAppServerV2 && w.WindowName is "primary" or "secondary").Where(w => w.WindowMinutes is > 0).ToArray();
        var owners = codex.Where(w => w.AccountKey is not null).Select(w => w.AccountKey).Distinct().Count();
        foreach (var w in codex)
        {
            var expired = w.IsLastGood || w.IsStale;
            var state = w.HasConflict || owners > 1 ? "conflict" : expired ? "expired"
                : string.IsNullOrEmpty(w.AccountKey) || w.AccountKey == "local" ? "local" : "current";
            rows.Add(Reading("openai", "current", w.WindowMinutes!.Value, w.Source, state, 100 - w.UsedPercent,
                w.ObservedAt, w.ResetsAt, w.ObservedAt + QuotaForecastV2Service.ReadingLifetime)
                with { WindowName = w.WindowName });
        }

        // A history series and its balance must be from the very same instance.
        // A model-only pool and a Gemini group with the same duration are different.
        var lines = quota.Lines.Where(l => l.Pool is not null)
            .ToLookup(l => (l.Provider, l.ScopeKey, l.PoolKey), l => l.Pool!);
        var googleInstances = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var b in quota.Balances)
        {
            if (b.Provider is not ("anthropic" or "google") || string.IsNullOrEmpty(b.ScopeKey)
                || string.IsNullOrEmpty(b.PoolKey)) continue;
            var tags = lines[(b.Provider, b.ScopeKey, b.PoolKey)];
            if (tags.Count() != 1) continue;
            var label = tags.First();
            int minutes;
            string slot;
            if (b.Provider == "google")
            {
                if (!string.Equals(label.GroupName, "Gemini Models", StringComparison.OrdinalIgnoreCase)
                    && !(label.GroupName is null && label.PoolName?.StartsWith("Gemini ",
                        StringComparison.OrdinalIgnoreCase) == true)) continue;
                if (label.WindowSeconds is not (18000 or 604800)) continue;
                minutes = label.WindowSeconds.Value / 60;
                if (!googleInstances.TryGetValue(b.ScopeKey, out var alias))
                    googleInstances[b.ScopeKey] = alias = "gemini-" + (googleInstances.Count + 1);
                slot = alias;
            }
            else
            {
                if (b.Slot is not ("personal" or "school") || label.Slot != b.Slot ||
                    label.Scope is not ("five_hour" or "weekly_all")) continue;
                slot = b.Slot;
                minutes = label.Scope == "five_hour" ? 300 : 10080;
            }
            var state = b.State switch
            {
                "observed" or "active" when b.Basis == "native" => "current",
                "expired" or "stale" or "reset_pending" => "expired",
                "conflict" => "conflict",
                "inactive" => "inactive",
                _ => "missing"
            };
            rows.Add(Reading(b.Provider, slot, minutes, b.Provider == "google" ? "antigravity" : "claude_native",
                state, b.Provider == "anthropic" && b.ResetAt is null && state == "current"
                    ? b.UsedPercent == 0 ? b.RemainingPercent : null
                    : b.RemainingPercent ?? (b.UsedPercent is { } used ? 100 - used : null),
                b.ObservedAt, b.ResetAt, b.ValidUntil));
        }

        var ordered = rows.GroupBy(r => (r.Provider, r.Slot, r.Minutes))
            .Select(group =>
            {
                // When an old pool was renamed, keep the live one. Ties are
                // not resolvable by input order or by taking the higher value.
                var fresh = group.Where(r => r.RemainingPercent.HasValue).ToArray();
                var options = fresh.Length == 0 ? group.ToArray() : fresh;
                var latest = options.Max(r => r.ObservedAt);
                var matches = options.Where(r => r.ObservedAt == latest).ToArray();
                return matches.Length == 1 ? matches[0] : matches[0] with { State = "conflict",
                    RemainingPercent = null, PreviousPercent = null, ResetAt = null, ValidUntil = null };
            })
            .OrderBy(r => r.Provider switch { "openai" => 0, "anthropic" => 1, _ => 2 })
            .ThenBy(r => r.Slot, StringComparer.Ordinal).ThenBy(r => r.Minutes).ToArray();
        var tomorrow = AnalyticsCalendar.Midnight(TimeZoneInfo.ConvertTime(at, zone).Date.AddDays(1), zone);
        return new(at, tomorrow, ordered, today?.Exact, today?.Coverage ?? "unavailable");

        QuickLookRow Reading(string provider, string slot, int minutes, string source, string state,
            double? left, DateTimeOffset? observed, DateTimeOffset? reset, DateTimeOffset? validUntil)
        {
            if (state is "local" or "current" or "expired" &&
                (left is not (>= 0 and <= 100) || observed is null || observed > now || minutes <= 0))
                state = "missing";
            var fresh = state is "local" or "current";
            var row = new QuickLookRow(provider, slot, minutes, source, state, fresh ? left : null,
                state == "expired" ? left : null, observed, fresh || state == "expired" ? reset : null, validUntil);
            return row.At(now);
        }
    }
}
