using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using TokenScope.Core.Analytics;
using TokenScope.Core.Domain;
using TokenScope.Core.Storage;

internal static class QuotaJointReplay
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static async Task RunAsync(string path, string instant, string prefix, string clock)
    {
        var at = DateTimeOffset.Parse(instant, CultureInfo.InvariantCulture);
        var timer = Stopwatch.StartNew();
        ForecastInput input;
        if (path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase))
        {
            await using var compressed = new GZipStream(File.OpenRead(path), CompressionMode.Decompress);
            input = (await JsonSerializer.DeserializeAsync<ForecastInput>(compressed, Json))!;
        }
        else
        {
            input = await new TelemetryRepository(path).ReadQuotaForecastAsync(at, default);
            var sessions = new Dictionary<string, int>();
            string? Redact(string? session)
            {
                if (session is null) return null;
                sessions.TryAdd(session, sessions.Count);
                return sessions[session].ToString(CultureInfo.InvariantCulture);
            }
            // No provider identity, session names, balances or credentials in the local replay fixture.
            var accounts = input.Readings.Select(r => r.Account).OfType<string>().Distinct()
                .Select((id, i) => (id, label: $"account-{i}")).ToDictionary(x => x.id, x => x.label);
            string? Account(string? account) => account is null ? null : accounts[account];
            input = new(input.Readings.Select(r => r with { Account = Account(r.Account), Session = Redact(r.Session) }).ToArray(),
                input.Calls.Select(c => c with { Account = Account(c.Account) }).ToArray(), input.Gaps, []);
            await using var compressed = new GZipStream(File.Create(prefix + ".inputs.gz"), CompressionLevel.Fastest);
            await JsonSerializer.SerializeAsync(compressed, input, Json);
        }
        Console.WriteLine($"G{TelemetryRepository.ActiveCodexUsageLedgerGeneration}: {input.Readings.Count} readings, {input.Calls.Count} calls; read {timer.Elapsed}.");
        timer.Restart();
        if (clock is not ("verified" or "immediate" or "p95")) throw new ArgumentException(nameof(clock));
        var result = QuotaForecastV2Service.Calculate(input, at, new(MeterClock: clock));
        Console.WriteLine($"Calculated in {timer.Elapsed}; {result.RulerHistory.Count} windows, {result.Quality.ClosedWindows} closed in active regime.");
        var data = result.Calibration!;
        await File.WriteAllTextAsync(prefix + ".json", JsonSerializer.Serialize(result, Json));
        await using var file = File.Create(prefix + ".scores.json");
        await JsonSerializer.SerializeAsync(file, new
        {
            clock, scoringClock = result.Quality.ScoringClock, result.Quality.MethodVersion, spans = data.Spans.Values,
            journal = data.Journal.Values.Select(x => new { x.Id, x.Window, x.At, x.Trigger, x.Used, x.Basis,
                x.AvailableAt, x.IssuedAt, x.PriceVersion, x.NextBand, x.TailBand, x.Family, x.Step, x.Rounding,
                x.Points, x.PrefixUnits, x.UnitsPerPoint, x.RemainingUnits, x.TokensPerPoint, x.UnitsPerHour,
                x.TokensPerHour, x.Hours, lagP95 = x.Meter?.LagP95, clock = x.Meter?.Source.Clock }),
            scores = data.Scores.Values, events = data.Events.Values
        }, Json);
    }
}
