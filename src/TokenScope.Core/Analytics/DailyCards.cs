using TokenScope.Core.Accounting;
using TokenScope.Core.Domain;

namespace TokenScope.Core.Analytics;

/// <summary>
/// One pricing pass asks for the same few cards hundreds of thousands of times.
/// The rate ledger has at most one cut-over in a UTC day, so a card that is equal
/// on the day's first and last tick holds for the whole day and can be shared. On
/// any other day each response is quoted at its own instant. No price, date or
/// threshold is repeated here, and nothing outlives the pass.
/// </summary>
internal sealed class DailyCards
{
    // A day has a handful of model and speed pairs. Never search a long list.
    private const int Limit = 32;
    private readonly List<(string Model, string Tier, string Plan, CodexQuote? Card)> _cards = [];
    private long _day = -1;

    public CodexQuote Quote(ForecastCall call, string plan)
    {
        var day = call.At.UtcTicks / TimeSpan.TicksPerDay;
        if (day != _day)
        {
            _cards.Clear();
            _day = day;
        }
        foreach (var (model, tier, owner, card) in _cards)
            if (model == call.Model && tier == call.Tier && owner == plan)
                return card ?? CodexRateLedger.Quote(call.Model, call.At, plan, call.Tier);
        if (_cards.Count == Limit) return CodexRateLedger.Quote(call.Model, call.At, plan, call.Tier);
        var midnight = new DateTimeOffset(day * TimeSpan.TicksPerDay, TimeSpan.Zero);
        var opening = CodexRateLedger.Quote(call.Model, midnight, plan, call.Tier);
        var closing = CodexRateLedger.Quote(call.Model, midnight.AddTicks(TimeSpan.TicksPerDay - 1), plan, call.Tier);
        var shared = opening == closing ? opening : null;
        _cards.Add((call.Model, call.Tier, plan, shared));
        return shared ?? CodexRateLedger.Quote(call.Model, call.At, plan, call.Tier);
    }
}
