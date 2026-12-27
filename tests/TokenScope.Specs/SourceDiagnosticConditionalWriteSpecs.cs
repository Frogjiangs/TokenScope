using TokenScope.Core.Domain;
using TokenScope.Core.Storage;

public static class SourceDiagnosticConditionalWriteSpecs
{
    private const string LocalSourceId = "codex-local-jsonl";
    private const string CompatibilitySourceId = "codex-schema-compatibility";
    private const string ForkLineageSourceId = "codex-fork-lineage";

    public static async Task RunAllAsync()
    {
        await NewDegradedIsNotOverwrittenByStaleHealthyAsync();
        await NewPartialIsNotOverwrittenByStaleHealthyAsync();
        await ExactLegacyExpectedCanBeHealedAsync();
    }

    public static async Task NewDegradedIsNotOverwrittenByStaleHealthyAsync()
    {
        await WithRepositoryAsync(
            async repository =>
            {
                var now = DateTimeOffset.UtcNow;
                var staleHealthy = Diagnostic(
                    LocalSourceId,
                    "healthy",
                    "Compatibility is healthy.",
                    now.AddSeconds(-1));
                var currentDegraded = Diagnostic(
                    LocalSourceId,
                    "degraded",
                    "A newly observed unsupported schema shape remains visible.",
                    now,
                    parseErrors: 1);

                var inserted = await repository.TryReplaceSourceDiagnosticAsync(
                    expected: null,
                    currentDegraded);
                Expect(inserted, "The initial conditional insert did not write.");

                var replaced = await repository.TryReplaceSourceDiagnosticAsync(
                    expected: null,
                    staleHealthy);
                Expect(
                    !replaced,
                    "A stale healthy insert overwrote a newer degraded diagnostic.");
                ExpectDiagnostic(
                    await ReadDiagnosticAsync(repository, LocalSourceId),
                    currentDegraded,
                    "The newer degraded diagnostic was not retained.");
            });
    }

    public static async Task NewPartialIsNotOverwrittenByStaleHealthyAsync()
    {
        await WithRepositoryAsync(
            async repository =>
            {
                var now = DateTimeOffset.UtcNow;
                var legacyExpected = Diagnostic(
                    ForkLineageSourceId,
                    "degraded",
                    "Accepted supported event data while ignoring 1 compatibility "
                    + "field(s); first: payload.forked_from_id.",
                    now.AddSeconds(-2),
                    parseErrors: 1);
                var staleHealthy = Diagnostic(
                    ForkLineageSourceId,
                    "healthy",
                    "Compatibility is healthy.",
                    now.AddSeconds(-1));
                var currentPartial = Diagnostic(
                    ForkLineageSourceId,
                    "partial",
                    "A newer incomplete observation remains neutral and visible.",
                    now);

                await repository.UpsertSourceDiagnosticAsync(legacyExpected);
                await repository.UpsertSourceDiagnosticAsync(currentPartial);

                var replaced = await repository.TryReplaceSourceDiagnosticAsync(
                    legacyExpected,
                    staleHealthy);
                Expect(
                    !replaced,
                    "A stale healthy replacement overwrote a newer partial diagnostic.");
                ExpectDiagnostic(
                    await ReadDiagnosticAsync(repository, ForkLineageSourceId),
                    currentPartial,
                    "The newer partial diagnostic was not retained.");
            });
    }

    public static async Task ExactLegacyExpectedCanBeHealedAsync()
    {
        await WithRepositoryAsync(
            async repository =>
            {
                var now = DateTimeOffset.UtcNow;
                var legacyExpected = Diagnostic(
                    CompatibilitySourceId,
                    "degraded",
                    "Accepted supported event data while ignoring 1 compatibility "
                    + "field(s); first: payload.forked_from_id.",
                    now.AddSeconds(-1),
                    parsedEvents: 21,
                    parseErrors: 1,
                    coveragePercent: 64);
                var replacement = Diagnostic(
                    CompatibilitySourceId,
                    "healthy",
                    "Compatibility is healthy.",
                    now,
                    parsedEvents: 34,
                    coveragePercent: 100);

                await repository.UpsertSourceDiagnosticAsync(legacyExpected);

                var replaced = await repository.TryReplaceSourceDiagnosticAsync(
                    legacyExpected,
                    replacement);
                Expect(
                    replaced,
                    "An exact legacy expected row was not conditionally healed.");
                ExpectDiagnostic(
                    await ReadDiagnosticAsync(repository, CompatibilitySourceId),
                    replacement,
                    "The exact legacy diagnostic was not fully replaced.");
            });
    }

    private static SourceDiagnostic Diagnostic(
        string sourceId,
        string state,
        string message,
        DateTimeOffset updatedAt,
        long parsedEvents = 0,
        long parseErrors = 0,
        long skippedOversizedLines = 0,
        double coveragePercent = 0)
    {
        return new SourceDiagnostic(
            sourceId,
            "codex",
            state,
            message,
            updatedAt,
            parsedEvents,
            parseErrors,
            skippedOversizedLines,
            coveragePercent);
    }

    private static async Task<SourceDiagnostic> ReadDiagnosticAsync(
        TelemetryRepository repository,
        string sourceId)
    {
        var diagnostics = await repository.GetDiagnosticsAsync();
        var diagnostic = diagnostics.SingleOrDefault(
            item => item.SourceId == sourceId);
        return diagnostic
               ?? throw new InvalidOperationException(
                   "The expected source diagnostic was not stored.");
    }

    private static void ExpectDiagnostic(
        SourceDiagnostic actual,
        SourceDiagnostic expected,
        string message)
    {
        Expect(actual == expected, message);
    }

    private static async Task WithRepositoryAsync(
        Func<TelemetryRepository, Task> test)
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            $"tokenscope-diagnostic-cas-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var repository = new TelemetryRepository(
                Path.Combine(root, "tokenscope.db"));
            await repository.InitializeAsync();
            await test(repository);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
