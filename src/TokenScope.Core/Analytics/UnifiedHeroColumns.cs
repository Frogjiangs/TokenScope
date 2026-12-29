using TokenScope.Core.Forecast;

namespace TokenScope.Core.Analytics;

// The v4 rows are authoritative. Keep the original single-window fields for clients
// opened before the upgrade, without running or updating the old calibrators.
internal sealed record UnifiedHeroColumns(
    UnifiedForecastRolloutPolicy Policy,
    IReadOnlyList<UnifiedForecastWireResponse> Responses,
    bool Refreshing = false)
{
    private IReadOnlyList<UnifiedForecastWirePool> Pools(string provider) =>
        Responses.FirstOrDefault(x => x.Provider == provider)?.Pools ?? [];

    private static string Label(UnifiedForecastWirePool pool) =>
        pool.WindowMinutes == 300 ? "5 小时" : "7 天周窗";

    private static HeroModelQuote[] Models(UnifiedForecastWirePool pool) =>
        pool.Models.Where(m => m.ConfidenceTier != "T4").Select(m => new HeroModelQuote(
            m.ModelId, m.ModelId switch
            {
                "gpt-6.3-astra" => "GPT-6.3 Astra",
                "gpt-6.2-sol" => "GPT-6.2 Sol",
                "claude-opus-5-6" => "Opus 5.6",
                "claude-fable-5-2" => "Fable 5.2",
                _ => m.ModelId
            }, Label(pool), pool.RemainingPercent, pool.ResetsAt, m.LeftTokens, m.RoundTokens,
            m.UsdPerMillion, m.LeftUsd, m.RoundUsd.Value)).ToArray();

    public HeroOpenAiColumn OpenAi()
    {
        var pool = Pools("openai").MinBy(p => p.WindowMinutes);
        if (pool is null) return new("主窗", null, null, null, "unavailable", null, null, []);
        var models = Models(pool);
        var headline = models.FirstOrDefault(m => m.ModelId == "gpt-6.3-astra") ?? models.FirstOrDefault();
        return new(Label(pool), pool.RemainingPercent, pool.ObservedAt, pool.ResetsAt,
            headline is null ? "unavailable" : "unified", headline?.ApiRefLeftUsd, headline?.ApiRefRoundUsd, models);
    }

    public HeroAnthropicColumn Anthropic()
    {
        var pools = Pools("claude");
        var accounts = new List<HeroAnthropicAccount>(2);
        foreach (var slot in new[] { "personal", "school" })
        {
            var session = pools.FirstOrDefault(p => p.FigureId == $"claude.{slot}.5h");
            var week = pools.FirstOrDefault(p => p.FigureId == $"claude.{slot}.7d");
            var useSession = slot == "school" || week is null
                || (week.RemainingPercent != 0 && session?.ResetsAt is not null);
            var pool = useSession ? session ?? week : week;
            if (pool is null) continue;
            var models = Models(pool);
            var opus = models.FirstOrDefault(m => m.ModelId == "claude-opus-5-6");
            accounts.Add(new(slot, pool.WindowMinutes == 300 ? "five_hour" : "weekly_all", Label(pool),
                pool.RemainingPercent, pool.ObservedAt, pool.ResetsAt, opus?.ApiRefLeftUsd, opus?.ApiRefRoundUsd, models));
        }
        return new([.. accounts]);
    }

    public HeroObservedColumn Google()
    {
        var windows = new List<HeroObservedWindow>(2);
        foreach (var pool in Pools("google"))
        {
            if (pool.Slot != "google") continue;
            var neon = pool.Models.FirstOrDefault(m => m.ModelId == "gemini-4-neon" && m.ConfidenceTier != "T4");
            windows.Add(new(pool.WindowMinutes == 300 ? "5h" : "weekly", Label(pool), "Gemini Models",
                pool.RemainingPercent, pool.ObservedAt, pool.ResetsAt,
                neon?.LeftTokens, neon?.RoundTokens, neon?.LeftUsd, neon?.RoundUsd.Value));
        }
        return new([.. windows]);
    }
}
