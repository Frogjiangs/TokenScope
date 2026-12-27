using TokenScope.Core.Analytics;
using TokenScope.Core.Domain;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;

internal static class QuotaA27Targets
{
    private static readonly DateTimeOffset Epoch = new(2026, 12, 11, 10, 0, 0, TimeSpan.Zero);
    private static DateTimeOffset T(int i) => Epoch.AddMinutes(i);
    private const string Sol = "gpt-6.2-sol";
    private static ForecastReading Read(int i, double y, bool timed = true) =>
        new(T(i), T(i), Epoch.AddDays(7), y, "codex_rollout", "test", Session: "main",
            Earliest: timed ? T(i) : null, Latest: timed ? T(i) : null, VerifiedOpening: i == 0);
    private static ForecastCall Call(int minute, string model, long tokens, bool timed = true) =>
        new(T(minute), model, "standard", tokens, 0, 0, 0, tokens, Account: "test",
            ChargeLatest: timed ? T(minute) : null);

    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    private static void Contains(object value, double truth, string name)
    {
        Require(value is JointValue { Low: { } lo } q && lo <= truth &&
            (q.High >= truth || q.High is null && q.Status == "unbounded" && lo > 0),
            $"{name}: {value} does not contain the feasible value {truth:R}.");
    }

    // All calls are in the last hour; the supplied witness is a legal
    // equal-price direction, so both the free fit and the card must cover it.
    private static void Targets(QuotaForecastV2 result, double used, long tokens, double units)
    {
        var points = 100 - used;
        var per = tokens / used;
        var joint = result.Ruler.Joint!;
        foreach (var mix in new[] { joint.Targets, joint.Card })
        {
            Contains(mix.TokensPerPoint, per, "mix per point");
            Contains(mix.RemainingTokens, points * per, "mix remaining");
            Contains(mix.Hours60m, points / used, "mix 60m");
            Contains(mix.Hours24h, points * 24 / used, "mix 24h");
        }
        foreach (var row in result.Models)
        {
            var cost = row.ModelId == Sol ? 50 : 200;
            var one = 1_000_000 * units / (used * cost);
            foreach (var target in new[] { row.Joint!.Targets, row.Joint.Card })
            {
                Contains(target.TokensPerPoint, one, "model per point");
                Contains(target.RemainingTokens, points * one, "model remaining");
                Contains(target.HoursAtCurrentThroughput, points * one / tokens, "model time");
            }
        }
    }

    public static Task Cover()
    {
        ForecastInput input = new([Read(0, 0, false), Read(1, 99, false)],
            [Call(1, Sol, 1_000_000, false)], [], []);
        var answer = QuotaForecastV2Service.Calculate(input, T(1));
        Targets(answer, 98.1, 1_000_000, 50);
        Require(answer.Window.RemainingPoints is Estimate { Value: 1, Low: .5, High: 1.5 } &&
            answer.Ruler.Joint!.Targets.RemainingTokens is JointValue { Low: 0, High: > 20_408 },
            "A display assumption and the physical outer bound were conflated.");
        var floor = QuotaForecastV2Service.Calculate(input, T(1), new(180, "floor"));
        Targets(floor, 98.1, 1_000_000, 50);
        Require(floor.Window.RemainingPoints != answer.Window.RemainingPoints &&
            ((JointValue)floor.Ruler.Joint!.Card.Hours24h).High ==
            ((JointValue)answer.Ruler.Joint!.Card.Hours24h).High,
            "Changing the display preference changed the joint feasible set.");

        ForecastInput mixed = new([Read(0, 0), Read(1, 50), Read(2, 99)],
            [Call(1, Sol, 1_000_000), Call(2, "gpt-6.2-astra", 250_000)], [], []);
        var concurrent = QuotaForecastV2Service.Calculate(mixed, T(2));
        Require(concurrent.Models.Count == 2, "One model vanished from the mixture.");
        Targets(concurrent, 98.1, 1_250_000, 100);

        var ceiling = input with { Readings = [Read(0, 0), Read(1, 99) with { Rounding = "ceil" }],
            Calls = [Call(1, Sol, 1_000_000)] };
        var active = QuotaForecastV2Service.Calculate(ceiling, T(1));
        Targets(active, 98.1, 1_000_000, 50);
        Require(active.Ruler.Joint!.Targets.RemainingTokens is JointValue { Low: > 0, Value: > 0 } &&
            QuotaForecastV2Service.Calculate(ceiling, T(2)).Ruler.Joint!.Targets.RemainingTokens
                is JointValue { Low: 0, High: > 0, PointStatus: "bound_only" },
            "An exact current reading lost its positive bound or a stale one guaranteed future budget.");
        var expired = QuotaForecastV2Service.Calculate(ceiling, Epoch.AddDays(7));
        Require(expired.Ruler.Joint!.Card.RemainingTokens is Unavailable { ReasonCode: "no_official_readings" } &&
            expired.Models.Single().Joint!.Targets.RemainingTokens is Unavailable,
            "A prior reset financed a current target.");
        return Task.CompletedTask;
    }

    public static async Task Service()
    {
        // Exercise both production readers with synthetic persisted inputs.
        // No private endpoint or substitute estimator is involved.
        var dir = Directory.CreateTempSubdirectory("quota-a27-");
        var repo = new TelemetryRepository(Path.Combine(dir.FullName, "synthetic.db"));
        try
        {
            await repo.InitializeAsync();
            const string session = "synthetic";
            await repo.UpsertSessionAsync(new SessionSnapshot
            {
                SessionId = session, Provider = "codex", SourcePath = "synthetic.jsonl",
                StartedAt = T(0), LastEventAt = T(1), Coverage = "full_history"
            });
            await repo.RecordCodexServiceTiersAsync(session, 0, 1, [new(session, T(0), "standard", Sol)]);
            var usage = new TokenUsage(1_000_000, 0, 0, 0, 0, 1_000_000);
            await repo.InsertTokenSampleAsync(new TokenSample("usage", "codex", session, T(1),
                usage, usage, false, ProvenanceGrade.LocalExact)
            {
                LogicalEventKey = EventKeyFactory.CreateLogicalToken("codex", session, 1), TokenOrdinal = 1,
                SemanticFingerprint = EventKeyFactory.CreateTokenSemanticFingerprint(T(1), usage, usage, null)
            });
            var rows = Enumerable.Range(0, 2).Select(i => new CodexRateLimitObservation
            {
                SourceEventKey = new string((char)('A' + i), 32),
                EquivalenceKey = new string((char)('C' + i), 32),
                Source = CodexRateLimitObservationSources.CodexAppServer,
                LimitId = "codex", PlanType = "pro", ObservedAt = T(i),
                ObservedAtRaw = T(i).UtcDateTime.ToString("O"), IngestedAt = T(i),
                PrimaryUsedPercent = i * 99, PrimaryWindowMinutes = 10080,
                PrimaryResetsAtUnix = Epoch.AddDays(7).ToUnixTimeSeconds()
            }).ToArray();
            await repo.InsertCodexRateLimitObservationsAsync(rows);
            var snapshot = await new QuotaForecastV2Service(repo).GetSnapshotAsync(T(1));
            Require(snapshot is { Window.UsedPercent: 99, Window.RemainingPercent: 1,
                    Ruler.PairedTokens: 1_000_000, Ruler.Joint: null, Capacity.Version: 1, Calibration: null }
                && snapshot.Diagnostics.ModelCosts.Single() is { Tokens: 1_000_000, IncludedUnits: 50, ApiUsd: 2 }
                && snapshot.Models.Single(model => model.Recent.Tokens > 0) is { ModelId: Sol, Recent.Tokens: 1_000_000 },
                "The ordinary repository and service path lost a priced call or official reading.");
            Require(snapshot.Capacity!.Models.Any(model => model.ModelId == Sol)
                && snapshot.Capacity.Models.All(model => model.Metered is null && model.HistoryMix is null),
                "An anonymous poll borrowed account-scoped model evidence.");
            // The comparison solver is available only for explicit offline replay.
            var replay = QuotaForecastV2Service.Calculate(await repo.ReadQuotaForecastAsync(T(1), default), T(1));
            Targets(replay, 98.1, 1_000_000, 50);
            Console.WriteLine($"Stored input: {snapshot.Window.UsedPercent}% / {snapshot.Ruler.PairedTokens} tokens; " +
                $"offline remaining upper {((JointValue)replay.Ruler.Joint!.Targets.RemainingTokens).High:R}.");
        }
        finally
        {
            repo.ClearIdleConnectionPool();
            dir.Delete(recursive: true);
        }
    }

    public static Task Faces()
    {
        void Band(ForecastReading row, double low, double high, bool falling = false)
        {
            var band = CodexJointProjection.Remaining(row, T(1), falling);
            Require(band.Low == low && band.High == high, $"Wrong quantization or censoring: {band}.");
        }
        Band(Read(1, 0), 99, 100);
        Band(Read(1, 0) with { Rounding = "ceil" }, 100, 100);
        Band(Read(1, 99), 0, 2);
        Band(Read(1, 99) with { Rounding = "round" }, .5, 1.5);
        Band(Read(1, 99) with { Rounding = "floor" }, 0, 1);
        Band(Read(1, 99) with { Rounding = "ceil" }, 1, 2);
        Band(Read(1, 99) with { Rounding = "ceil" }, 0, 2, true);
        Band(Read(1, 99.9) with { Step = .1, Rounding = "round" }, .05, .15);
        Band(Read(1, 75) with { Censor = "upper" }, 24, 100);
        Band(Read(1, 75) with { Censor = "lower" }, 0, 26);
        Band(Read(1, 100), 0, 1);
        Band(Read(1, 100) with { Rounding = "floor" }, 0, 0);
        Band(Read(1, 100) with { Rounding = "round" }, 0, .5);
        Band(Read(1, 100) with { Censor = "upper" }, 0, 100);

        ForecastInput At(double y) => new([Read(0, 0), Read(1, y)], [Call(1, Sol, 1_000_000)], [], []);
        Targets(QuotaForecastV2Service.Calculate(At(0), T(1)), .4, 1_000_000, 50);
        var capped = QuotaForecastV2Service.Calculate(At(100), T(1));
        Require(capped.Window.RemainingPoints is Estimate { Value: 0 } &&
            capped.Ruler.Joint!.Targets.RemainingTokens is JointValue { Low: 0, High: > 0 },
            "A clipped indication turned into an exact bill or changed the trial estimate.");
        Targets(capped, 99.1, 1_000_000, 50);
        return Task.CompletedTask;
    }
}
