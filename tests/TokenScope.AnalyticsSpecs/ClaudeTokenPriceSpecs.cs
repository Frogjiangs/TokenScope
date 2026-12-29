using Microsoft.Data.Sqlite;
using TokenScope.Core.Analytics;
using TokenScope.Core.ClaudeCode;

// What a million Claude Tokens costs on the overview: the last day of use of a model, for every account alone.
// Opus: input $4, output $20, from the cache $0.20. Fable: $8, $40, $0.20.
internal static class ClaudeTokenPriceSpecs
{
    private const string A = "aaaaaaaaaa", B = "bbbbbbbbbb", Opus = ClaudeModelPricing.CurrentOpus, Fable = "claude-fable-5-2";
    private static readonly DateTimeOffset Now = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Near(decimal got, decimal want, string message) =>
        Check(Math.Abs(got - want) < 0.0001m, $"{message} Expected ${want:F4}/M, got ${got:F4}/M.");

    private sealed class Ledger : IAsyncDisposable
    {
        // On a file, because a renewal opens the ledger with a connection of its own.
        private readonly string _path = Path.Combine(Path.GetTempPath(), "tokenscope-price-" + Guid.NewGuid().ToString("N") + ".db");
        private readonly SqliteConnection _db;
        private int _next;

        private Ledger() => _db = new(new SqliteConnectionStringBuilder { DataSource = _path, Pooling = false }.ToString());

        public static async Task<Ledger> CreateAsync()
        {
            var ledger = new Ledger();
            await ledger._db.OpenAsync();
            await ledger.RunAsync("""
                CREATE TABLE cc_messages (message_key TEXT PRIMARY KEY, observed_at TEXT, model TEXT, input_tokens INTEGER,
                    output_tokens INTEGER, cache_write_5m_tokens INTEGER, cache_write_1h_tokens INTEGER, cache_read_tokens INTEGER, speed TEXT);
                CREATE TABLE cc_message_attribution (message_key TEXT PRIMARY KEY, account TEXT);
                CREATE INDEX ix_cc_messages_time ON cc_messages(observed_at);
                CREATE TABLE cc_attribution_decisions (decision_id INTEGER PRIMARY KEY AUTOINCREMENT, message_key TEXT, account TEXT);
                CREATE TRIGGER decided AFTER INSERT ON cc_message_attribution
                    BEGIN INSERT INTO cc_attribution_decisions(message_key, account) VALUES (NEW.message_key, NEW.account); END;
                CREATE TRIGGER decided_again AFTER UPDATE ON cc_message_attribution
                    BEGIN INSERT INTO cc_attribution_decisions(message_key, account) VALUES (NEW.message_key, NEW.account); END;
                """);
            OverviewHeroEstimates.ForgetKeptClaudeFigures();
            return ledger;
        }

        public async Task RunAsync(string sql, params (string Name, object Value)[] values)
        {
            await using var q = _db.CreateCommand();
            q.CommandText = sql;
            foreach (var (name, value) in values) q.Parameters.AddWithValue(name, value);
            await q.ExecuteNonQueryAsync();
        }

        // `count` calls, a minute apart, the last one at `last`.
        public Task CallsAsync(string account, string model, DateTimeOffset last, int count, int input, int cached, int output, string speed = "standard") =>
            RunAsync("""
                WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i < $count - 1)
                INSERT INTO cc_messages SELECT $key || '-' || i, strftime('%Y-%m-%dT%H:%M:%fZ', $last, '-' || i || ' minutes'),
                    $model, $input, $output, 0, 0, $cached, $speed FROM n;
                WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i < $count - 1)
                INSERT INTO cc_message_attribution SELECT $key || '-' || i, $account || '001122' FROM n;
                """, ("$count", count), ("$key", ++_next), ("$last", ClaudeCodeStore.Format(last)), ("$model", model),
                ("$input", input), ("$cached", cached), ("$output", output), ("$speed", speed), ("$account", account));

        // The kept figures are thrown away first unless the spec is about them.
        public async Task<decimal> PriceAsync(string account, string model, DateTimeOffset? at = null, bool kept = false)
        {
            if (!kept) OverviewHeroEstimates.ForgetKeptClaudeFigures();
            var rates = await OverviewHeroEstimates.ReadAccountModelRatesKeptAsync(_db, [A, B], at ?? Now, default);
            return rates[account].TryGetValue(model, out var rate) ? rate * 1_000_000m : 0m;
        }

        // What the host does every minute, after the figures have become this much older.
        public async Task<decimal> RenewedAsync(string account, string model, TimeSpan later, DateTimeOffset? at = null)
        {
            await PriceAsync(account, model, at, kept: true); // a renewal goes by the clock of the last question
            OverviewHeroEstimates.AgeKeptClaudeFigures(later);
            await OverviewHeroEstimates.RenewKeptClaudeFiguresAsync(null, default);
            return await PriceAsync(account, model, at, kept: true);
        }

        public async ValueTask DisposeAsync()
        {
            OverviewHeroEstimates.ForgetKeptClaudeFigures();
            await _db.DisposeAsync();
            File.Delete(_path);
        }
    }

    private static decimal Cost(decimal input, decimal cached, decimal output, decimal inputPrice = 4m) =>
        (input * inputPrice + cached * 0.2m + output * inputPrice * 5m) / (input + cached + output);

    public static async Task AccountsStayApartAsync()
    {
        await using var ledger = await Ledger.CreateAsync();
        await ledger.CallsAsync(A, Opus, Now, 200, 1_000, 98_000, 1_000);
        await ledger.CallsAsync(B, Opus, Now, 200, 90_000, 0, 10_000);
        Near(await ledger.PriceAsync(A, Opus), Cost(1, 98, 1), "The first account took on the use of the second.");
        Near(await ledger.PriceAsync(B, Opus), Cost(90, 0, 10), "The second account took on the use of the first.");

        // One call of a new model: the rest of its hundred comes from the mix of its own account.
        await ledger.CallsAsync(A, Fable, Now, 1, 100_000, 0, 0);
        Near(await ledger.PriceAsync(A, Fable), (8m + 99 * Cost(200 * 1 + 100, 200 * 98, 200 * 1, 8m)) / 100,
            "A new model was filled up with the calls of another account.");
        Check(await ledger.PriceAsync(B, Fable) == 0m, "A model was priced for an account that never used it.");
    }

    public static async Task NewUseTakesOverWithinADayAsync()
    {
        await using var ledger = await Ledger.CreateAsync();
        for (var day = 29; day >= 1; day--) await ledger.CallsAsync(A, Opus, Now.AddDays(-day), 400, 1_000, 98_000, 1_000);
        var old = Cost(1, 98, 1);
        Near(await ledger.PriceAsync(A, Opus), old, "A month of the same use has its price.");
        // From here on without the cache. Half a day later the price is on its way, a day later it has arrived.
        await ledger.CallsAsync(A, Opus, Now.AddHours(-13), 200, 90_000, 0, 10_000);
        var half = await ledger.PriceAsync(A, Opus);
        Check(half > old * 2 && half < Cost(90, 0, 10), $"The price did not follow the new use: ${half}/M.");
        await ledger.CallsAsync(A, Opus, Now.AddHours(11), 400, 90_000, 0, 10_000);
        Near(await ledger.PriceAsync(A, Opus, Now.AddHours(11)), Cost(90, 0, 10), "A day after the change the use before it still counts.");
    }

    public static async Task FirstCallAfterAPauseAsync()
    {
        await using var ledger = await Ledger.CreateAsync();
        await ledger.CallsAsync(A, Opus, Now.AddDays(-21), 500, 1_000, 98_000, 1_000);
        await ledger.CallsAsync(A, Fable, Now.AddDays(-25), 300, 2_000, 96_000, 2_000);
        var before = Cost(1, 98, 1);
        Near(await ledger.PriceAsync(A, Opus), before, "Three weeks without a call changed the price.");
        Near(await ledger.PriceAsync(A, Fable), Cost(2, 96, 2, 8m), "A model keeps the price of its own last day.");

        // The whole account comes back with a call that found no cache. It joins the 99 before it.
        await ledger.CallsAsync(A, Opus, Now, 1, 100_000, 0, 0);
        Near(await ledger.PriceAsync(A, Opus), (99 * before + 4m) / 100, "The first call after three weeks decided alone.");
        Near(await ledger.PriceAsync(A, Fable), Cost(2, 96, 2, 8m), "A model that is still unused lost its price.");

        // Only one model comes back, in an account that is busy with another.
        await ledger.CallsAsync(A, Opus, Now, 400, 1_000, 98_000, 1_000);
        await ledger.CallsAsync(A, Fable, Now, 1, 100_000, 0, 0);
        Near(await ledger.PriceAsync(A, Fable), (99 * Cost(2, 96, 2, 8m) + 8m) / 100, "The first call of a model after three weeks decided its price.");

        // Nothing at all for more than a month.
        await ledger.CallsAsync(B, Fable, Now.AddDays(-60), 120, 2_000, 96_000, 2_000);
        Near(await ledger.PriceAsync(B, Fable), Cost(2, 96, 2, 8m), "An account left two months ago lost its price.");
    }

    public static async Task FastHasItsOwnPriceAsync()
    {
        await using var ledger = await Ledger.CreateAsync();
        await ledger.CallsAsync(A, Opus, Now, 200, 1_000, 98_000, 1_000);
        await ledger.CallsAsync(A, Opus, Now, 200, 1_000, 98_000, 1_000, "fast");
        Near(await ledger.PriceAsync(A, Opus), Cost(1, 98, 1), "Fast calls changed the price of the standard speed.");
        Near(await ledger.PriceAsync(A, Opus + ":fast"), 2 * Cost(1, 98, 1), "Fast calls cost twice the list price.");
        await ledger.CallsAsync(B, Opus, Now, 200, 1_000, 98_000, 1_000, "fast");
        Check(await ledger.PriceAsync(B, Opus) == 0m, "An account with fast calls only was given a standard price.");
        // Nine calls and then a Fast one: what the nine lack to a hundred is not charged at the Fast price.
        await ledger.RunAsync("DELETE FROM cc_messages;");
        await ledger.CallsAsync(B, Opus, Now.AddMinutes(-1), 9, 1_000, 98_000, 1_000);
        await ledger.CallsAsync(B, Opus, Now, 1, 1_000, 98_000, 1_000, "fast");
        Near(await ledger.PriceAsync(B, Opus), Cost(1, 98, 1), "One Fast call raised the price of the standard speed.");
    }

    public static async Task FewCallsAreFilledUpAsync()
    {
        await using var ledger = await Ledger.CreateAsync();
        // 300 calls of one model with a full cache, then a second model that starts without one.
        await ledger.CallsAsync(A, Opus, Now.AddHours(-2), 300, 1_000, 98_000, 1_000);
        decimal last = 0;
        foreach (var (count, calls) in new[] { (1, 1), (39, 40), (60, 100), (50, 150) })
        {
            await ledger.CallsAsync(A, Fable, Now.AddSeconds(calls), count, 90_000, 0, 10_000);
            var own = Cost(90, 0, 10, 8m);
            decimal all = 300 + calls, lacking = Math.Max(0, 100 - calls);
            var mix = Cost((300 * 1 + calls * 90) / all, 300 * 98 / all, (300 * 1 + calls * 10) / all, 8m);
            var price = await ledger.PriceAsync(A, Fable, Now.AddMinutes(5));
            Near(price, (calls * own + lacking * mix) / (calls + lacking), $"{calls} calls of a new model.");
            Check(price > last || calls > 100, "More calls of its own must weigh more.");
            last = price;
        }
        Near(last, Cost(90, 0, 10, 8m), "A hundred calls stand on their own.");
    }

    // A renewal reads two days. What lies further back is read once, and again after a day.
    public static async Task OlderMessagesAreReadOnceADayAsync()
    {
        await using var ledger = await Ledger.CreateAsync();
        await ledger.CallsAsync(A, Opus, Now, 200, 1_000, 98_000, 1_000);
        await ledger.CallsAsync(A, Fable, Now.AddDays(-20), 200, 2_000, 96_000, 2_000);
        var before = Cost(2, 96, 2, 8m);
        Near(await ledger.PriceAsync(A, Fable), before, "The last day of a model twenty days ago was not found.");
        await ledger.RunAsync("UPDATE cc_messages SET input_tokens = 98000, cache_read_tokens = 0;");
        Near(await ledger.RenewedAsync(A, Fable, TimeSpan.FromMinutes(20)), before, "A renewal went through weeks of messages.");
        Near(await ledger.PriceAsync(A, Opus, kept: true), Cost(98, 0, 1), "The renewal did not read the messages of today.");
        Near(await ledger.RenewedAsync(A, Fable, TimeSpan.FromHours(23.9)), Cost(98, 0, 2, 8m), "What was stored late was not noticed within a day.");
    }

    // Used while the program was not running, and more than a day old when it is stored: after the price was asked for first.
    public static async Task StoredLateCountsSoonAsync()
    {
        await using var ledger = await Ledger.CreateAsync();
        var soon = TimeSpan.FromMinutes(16);
        decimal old = Cost(1, 98, 1), late = Cost(60, 35, 5);
        // An account that is new here has no price until its first use is stored, however long ago that was.
        Check(await ledger.PriceAsync(B, Fable) == 0m, "An empty ledger has a price.");
        await ledger.CallsAsync(B, Fable, Now.AddDays(-3), 150, 2_000, 96_000, 2_000);
        Near(await ledger.RenewedAsync(B, Fable, soon), Cost(2, 96, 2, 8m), "The first use of an account, stored late, was not noticed.");

        // One that has been idle for thirty hours.
        await ledger.CallsAsync(A, Opus, Now.AddDays(-9), 150, 1_000, 98_000, 1_000);
        Near(await ledger.PriceAsync(A, Opus), old, "The use of nine days ago has its price.");
        await ledger.CallsAsync(A, Opus, Now.AddHours(-30), 150, 60_000, 35_000, 5_000);
        Near(await ledger.RenewedAsync(A, Opus, soon), late, "What was stored late did not count at the next renewal.");
        Near(await ledger.PriceAsync(B, Fable, kept: true), Cost(2, 96, 2, 8m), "The other account changed its price.");

        // It belongs to the other account after all.
        await ledger.RunAsync("UPDATE cc_message_attribution SET account = $b || '001122' WHERE message_key LIKE '3-%';", ("$b", B));
        Near(await ledger.RenewedAsync(A, Opus, soon), old, "Usage that went to another account still counts here.");
        Near(await ledger.PriceAsync(B, Opus, kept: true), late, "Usage that came from another account does not count.");

        // New use alone is no reason to go through the weeks before it.
        await ledger.RunAsync("UPDATE cc_messages SET input_tokens = 98000, cache_read_tokens = 0 WHERE model = $fable;", ("$fable", Fable));
        await ledger.CallsAsync(B, Opus, Now, 150, 1_000, 98_000, 1_000);
        Near(await ledger.RenewedAsync(B, Fable, soon), Cost(2, 96, 2, 8m), "New messages made a renewal go through weeks of messages.");
        Near(await ledger.PriceAsync(B, Opus, kept: true), old, "The renewal did not read the new messages.");
    }

    // The ledger alone decides: a program that has run for days and one that has just started say the same.
    public static async Task RestartChangesNothingAsync()
    {
        string[] models = [Opus, Fable, "claude-opus-5-5"];
        await using var ledger = await Ledger.CreateAsync();
        await ledger.CallsAsync(A, Opus, Now.AddDays(-20), 70, 1_000, 98_000, 1_000);
        await ledger.CallsAsync(A, Fable, Now.AddDays(-9), 40, 2_000, 90_000, 8_000);
        await ledger.PriceAsync(A, Opus);
        var running = new List<(DateTimeOffset At, decimal[] Prices)>();
        for (var step = 1; step <= 30; step++)
        {
            // Pauses of a day and more, a few calls now and then, and days with many. All of them after the step before.
            var at = Now.AddHours(5 * step);
            if (step % 7 == 2) await ledger.CallsAsync(A, Opus, at.AddHours(-1), 20 + step, 9_000 + 900 * step, 50_000, 1_000);
            if (step % 9 == 4) await ledger.CallsAsync(A, Fable, at.AddHours(-2), 45, 30_000, 1_000 * step, 2_000);
            if (step is 5 or 6 or 19) await ledger.CallsAsync(A, models[2], at.AddHours(-1), 150, 1_000 * step, 90_000, 3_000);
            await ledger.RenewedAsync(A, Opus, TimeSpan.FromHours(5), at);
            var prices = new decimal[models.Length];
            for (var i = 0; i < models.Length; i++) prices[i] = await ledger.PriceAsync(A, models[i], at, kept: true);
            running.Add((at, prices));
        }
        Check(running.Select(step => step.Prices[1]).Distinct().Count() > 4, "The prices of this ledger hardly move: nothing is proven.");
        for (var step = running.Count - 1; step >= 0; step--)
        {
            var (at, prices) = running[step];
            await ledger.RunAsync("DELETE FROM cc_messages WHERE observed_at > $at;", ("$at", ClaudeCodeStore.Format(at)));
            for (var i = 0; i < models.Length; i++)
                Near(prices[i], await ledger.PriceAsync(A, models[i], at), $"After {5 * (step + 1)} hours a restart changes the price of {models[i]}.");
        }
    }
}
