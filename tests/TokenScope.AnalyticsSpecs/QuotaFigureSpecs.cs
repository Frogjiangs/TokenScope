using System.Text.Json;
using TokenScope.Core.Analytics;
using TokenScope.Core.Domain;

internal static class QuotaFigureSpecs
{
    private static void Check(bool ok, string detail)
    {
        if (!ok) throw new InvalidOperationException(detail);
    }

    private static readonly DateTimeOffset Now = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);

    // The page is held to the same table by quota-figures.spec.mjs.
    internal static Task StatesAsync()
    {
        using var table = JsonDocument.Parse(typeof(QuotaFigureSpecs).Assembly.GetManifestResourceStream("quota-states.json")!);
        foreach (var one in table.RootElement.GetProperty("cases").EnumerateArray())
        {
            DateTimeOffset? Time(string name) => one.GetProperty(name) is { ValueKind: JsonValueKind.String } value ? value.GetDateTimeOffset() : null;
            string? Text(string name) => one.GetProperty(name).GetString();
            double? left = one.GetProperty("left") is { ValueKind: JsonValueKind.Number } number ? number.GetDouble() : null;
            var figure = new QuotaFigure("claude.personal.7d", "anthropic", "personal", 10080, "claude_native", left, Time("readAt"), Time("staleAt"),
                Time("resetsAt"), Text("hold")).At(Time("now")!.Value);
            Check(figure.State == Text("state") && figure.Until == Time("until"),
                $"{Text("name")}: {figure.State} until {figure.Until:O} instead of {Text("state")} until {Text("until")}");
            Check(figure.Left == left && figure.ReadAt == Time("readAt"), $"{Text("name")}: the number or its time did not stay.");
        }
        return Task.CompletedTask;
    }

    internal static Task PoolsAsync()
    {
        OverviewBalance B(string provider, string? slot, string pool, double? left, string state = "active", string scope = "a", int age = 1) =>
            new(provider, "private-" + scope, slot, pool, null, left is null ? null : Now.AddMinutes(-age), left is null ? null : Now.AddDays(1),
                100 - left, left, null, null, [], state, "native", null, []);
        OverviewLine L(OverviewBalance b, OverviewHistoryPool tags, params OverviewPoint[] points) =>
            new(b.Provider, b.ScopeKey, b.PoolKey, points, []) { Pool = tags };
        var week = new QuotaWindowStatus("primary", 97, 10080, Now.AddDays(2), "pro", "codex_jsonl", Now.AddMinutes(-1), Now.AddMinutes(-1),
            false, false, false, ProvenanceGrade.OfficialLive) { AccountKey = "never-public" };
        var personal = B("anthropic", "personal", "p7", 9.7);
        var five = B("anthropic", "personal", "p5", 100) with { ResetAt = null };
        var opus = B("anthropic", "personal", "po", 30);
        var school = B("anthropic", "school", "s5", null, "unavailable", "b");
        var gemini = B("google", null, "g7", 95, "observed", "c");
        var other = B("google", null, "x5", 100, "observed", "c");
        var second = B("google", null, "g7", 12, "observed", "d");
        OverviewQuota quota = new([personal, five, opus, school, gemini, other, second], [
            L(personal, new("personal", "weekly_all")), L(five, new("personal", "five_hour")), L(opus, new("personal", "weekly_opus")),
            L(school, new("school", "five_hour"), new(Now.AddHours(-3), 40, Now.AddHours(1), null), new(Now.AddHours(-2), null, null, "missing")),
            L(gemini, new(GroupName: "Gemini Models", WindowSeconds: 604800)), L(other, new(GroupName: "Claude and GPT", WindowSeconds: 18000)),
            L(second, new(GroupName: "Gemini Models", WindowSeconds: 604800))]) { CodexWindows = [week] };
        var figures = QuotaFigures.Build(quota, Now).ToDictionary(f => f.Id);
        Check(string.Join(" ", figures.Keys) == "openai.7d claude.personal.5h claude.personal.7d claude.personal.7d.opus claude.school.5h"
            + " google-2.gemini.7d google.gemini.7d google.other.5h.claude-and-gpt", "Pools: " + string.Join(" ", figures.Keys));
        Check(figures["openai.7d"] is { Left: 3, State: "current" } && figures["claude.personal.7d"] is { Left: 9.7, State: "current" }
            && figures["claude.personal.5h"] is { Left: 100, State: "idle" } && figures["claude.personal.7d.opus"] is { Left: 30 }
            && figures["google.gemini.7d"] is { Left: 95, State: "current" } && figures["google-2.gemini.7d"] is { Left: 12 },
            "A pool took the number of another one.");
        Check(figures["claude.school.5h"] is { Left: 60, State: "last", Hold: "lost" } lost && lost.ReadAt == Now.AddHours(-3)
            && lost.At(Now.AddHours(1)).State == "reset", "What was read last is gone, or passes for a current reading.");
        var text = JsonSerializer.Serialize(figures.Values);
        Check(!text.Contains("private-") && !text.Contains("never-public"), "The name of an account got out.");

        // Two sources at odds, and an account that changes while both windows are kept.
        Check(QuotaFigures.Build(quota with { CodexWindows = [week with { HasConflict = true }] }, Now)[0] is { State: "conflict" }
            && QuotaFigures.Build(quota with { CodexWindows = [week, week with { WindowMinutes = 300, WindowName = "secondary", AccountKey = "another" }] }, Now)
                .Where(f => f.Provider == "openai").All(f => f.State == "conflict"), "A conflict was hidden.");
        // A pool under a new name is there twice for a while.
        var renamed = personal with { PoolKey = "p7-old", RemainingPercent = 55, UsedPercent = 45, ObservedAt = Now.AddMinutes(-10) };
        QuotaFigure Twice(OverviewBalance b) => QuotaFigures.Build(new([personal, b], [L(personal, new("personal", "weekly_all")),
            L(b, new("personal", "weekly_all"))]), Now).Single();
        Check(Twice(renamed) is { Left: 9.7, State: "current" } && Twice(renamed with { ObservedAt = personal.ObservedAt }) is { Left: null, State: "conflict" },
            "The older name won, or one of two equal ones was picked.");
        return Task.CompletedTask;
    }

    // A number of which nobody knows whose it is, or in which round, is not the current one.
    internal static Task UnconfirmedAsync()
    {
        OverviewBalance B(string provider, string pool, string state, double used = 40, params string[] reasons) => new(provider, "a",
            provider == "anthropic" ? "personal" : null, pool, null, Now.AddMinutes(-1), Now.AddDays(1), used, state == "active" ? 100 - used : null, null, null, [],
            state, "native", null, reasons);
        string Shown(IEnumerable<QuotaFigure> figures) => string.Join(" ", figures.Select(f => $"{f.Id}={f.Left}:{f.State}"));
        string One(OverviewBalance b, OverviewHistoryPool pool, params OverviewPoint[] points) => Shown(QuotaFigures.Build(new([b],
            [new(b.Provider, b.ScopeKey, b.PoolKey, points, []) { Pool = pool }]), Now));
        foreach (var state in new[] { "unverified", "plan_unverified", "unknown_state", "invalid_window" })
            Check(One(B("anthropic", "p", state), new("personal", "weekly_all")) == "claude.personal.7d=60:last", $"{state}: "
                + One(B("anthropic", "p", state), new("personal", "weekly_all")));
        Check(One(B("anthropic", "p", "active"), new("personal", "weekly_all")) == "claude.personal.7d=60:current", "A confirmed reading is not the current one.");
        // The source itself says that this limit does not count. Nobody has to confirm anything, and nothing is left of it. It says
        // the same of a pool that has been used and only does not limit at the moment: that one has a number.
        foreach (var (used, shown) in new[] { (0d, "100:off"), (40d, "60:current") })
            Check(One(B("anthropic", "p", "inactive", used), new("personal", "weekly_all")) == "claude.personal.7d=" + shown, $"A limit that does not count, with {used}% used: "
                + One(B("anthropic", "p", "inactive", used), new("personal", "weekly_all")));
        QuotaWindowStatus Codex(string? account) => new("primary", 40, 10080, Now.AddDays(2), "pro", "codex_jsonl", Now.AddMinutes(-1), Now.AddMinutes(-1),
            false, false, false, ProvenanceGrade.OfficialLive) { AccountKey = account };
        Check(Shown(QuotaFigures.Build(new([], []) { CodexWindows = [Codex(null)] }, Now)) == "openai.7d=60:last"
            && Shown(QuotaFigures.Build(new([], []) { CodexWindows = [Codex("a")] }, Now)) == "openai.7d=60:current", "A reading without an account passes for a current one.");
        // Google calls the balance unavailable and names the conflict among the reasons.
        var google = B("google", "g", "unavailable", reasons: "conflict") with { UsedPercent = null, ObservedAt = null, ResetAt = null };
        var conflict = One(google, new(GroupName: "Gemini Models", WindowSeconds: 604800), new(Now.AddHours(-1), 10, Now.AddDays(1), null), new(Now.AddMinutes(-1), null, null, "conflict"));
        Check(conflict == "google.gemini.7d=90:conflict", "A conflict at Google: " + conflict);
        return Task.CompletedTask;
    }

    // Two pools that are not the same have two names.
    internal static Task NamesAsync()
    {
        OverviewBalance B(string provider, string pool, double used) => new(provider, "a", provider == "anthropic" ? "personal" : null, pool, null,
            Now.AddMinutes(-1), Now.AddDays(1), used, 100 - used, null, null, [], "active", "native", null, []);
        OverviewLine L(OverviewBalance b, OverviewHistoryPool pool) => new(b.Provider, b.ScopeKey, b.PoolKey, [], []) { Pool = pool };
        OverviewBalance[] pools = [B("anthropic", "c1", 10), B("anthropic", "c2", 20), B("google", "g1", 30), B("google", "g2", 40)];
        var shown = string.Join(" ", QuotaFigures.Build(new(pools, [L(pools[0], new("personal", "weekly_scoped", "Fable 5")), L(pools[1], new("personal", "weekly_scoped", "Opus")),
            L(pools[2], new(PoolName: "Claude Sonnet", WindowSeconds: 18000)), L(pools[3], new(PoolName: "GPT-OSS", WindowSeconds: 18000))]), Now).Select(f => $"{f.Id}={f.Left}"));
        Check(shown == "claude.personal.7d.scoped-fable-5=90 claude.personal.7d.scoped-opus=80 google.other.5h.claude-sonnet=70 google.other.5h.gpt-oss=60", "Names: " + shown);
        return Task.CompletedTask;
    }
}
