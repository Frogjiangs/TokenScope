using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Analytics;
using TokenScope.Core.Domain;
using TokenScope.Core.Ingestion;
using TokenScope.Core.Storage;

/// <summary>
/// Whatever a batch of Codex responses is stored for, the ledger names the conversations it can change, all of them and
/// no others. The overview then reads these again. Reading everything takes seconds after a year of usage, and somebody
/// who comes back to the page would have to wait for it whenever a conversation has just begun.
/// </summary>
internal static class OverviewLedgerNamesSpecs
{
    private static void Check(bool pass, string message)
    {
        if (!pass) throw new InvalidOperationException(message);
    }

    public static async Task RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("tokenscope-overview-names-");
        try { await RunAsync(new(Path.Combine(root.FullName, "codex.db")), root.FullName); }
        finally
        {
            SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }

    private static async Task RunAsync(TelemetryRepository repository, string folder)
    {
        await repository.InitializeAsync();
        var now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var (start, line, seen, known) = (now.AddMinutes(-30), 0, 0L, (OverviewLedger?)null);
        static string Who(int n) => $"{n:D8}-1111-4111-8111-111111111111";
        CodexResponseLedgerTracker File(int n, int page = 0) => new(Path.Combine(folder, $"rollout-2026-10-30T10-00-{page:D2}-{Who(n)}.jsonl"));
        // A file whose name tells no conversation belongs to the one its first line names.
        CodexResponseLedgerTracker Loose(int n)
        {
            var file = new CodexResponseLedgerTracker(Path.Combine(folder, "loose.jsonl"));
            file.ProcessLine(JsonSerializer.Serialize(new { timestamp = start, type = "session_meta", payload = new { id = Who(n), timestamp = start, cwd = "/made-up", model_provider = "openai" } }), 0, new());
            Check(file.OwnerSessionId == Who(n), $"The file belongs to {file.OwnerSessionId}.");
            return file;
        }
        async Task Store(CodexResponseLedgerTracker file, Action<CodexResponseLedgerBatch> fill)
        {
            var batch = new CodexResponseLedgerBatch();
            fill(batch);
            file.ProcessedOffset = ++line * 100;
            await repository.ApplyCodexResponseLedgerBatchAsync(file, batch, file.ProcessedOffset, now.UtcDateTime, completed: true);
        }
        Task Respond(CodexResponseLedgerTracker file, string id, int tokens, string print = "m", string? turn = null, string? model = "gpt-6.3-astra") => Store(file, batch =>
        {
            var at = start.AddSeconds(++line);
            file.Stats.FirstRecordAt ??= at;
            file.Stats.RecordsSeen++;
            batch.Responses.Add(new("openai", print, id, file.OwnerSessionId, null, turn, null, at, file.SourcePath, line, line * 100, new(tokens, 0, 0, 0, 0, tokens), model, null, null, "root", null, null, null));
        });
        async Task<DateTimeOffset> Count(int n, int tokens)
        {
            var (at, usage, id, path) = (start.AddSeconds(++line), new TokenUsage(tokens, 0, 0, 0, 0, tokens), "count-" + line, File(n).SourcePath);
            await repository.CommitCollectorTokenBatchAsync([new TokenSample(id, "codex", Who(n), at, usage, usage, false, ProvenanceGrade.LocalExact) { LogicalEventKey = id, TokenOrdinal = line, SemanticFingerprint = id }],
                new(path, line, line, now, null, now), new("codex", path, line, id, now));
            return at;
        }
        async Task Is(string what, string expected, params int[] concerned)
        {
            static string Say(OverviewLedger ledger) => string.Join(" ", ledger.Rows.Select(row => $"{int.Parse(row.Session![..8])}:{row.Tokens:0}{(row.Model is null ? "?" : "")}").Order(StringComparer.Ordinal));
            var full = await repository.ReadOverviewCodexForCacheAsync(now, default);
            Check(Say(full) == expected, $"{what}: {expected} was expected, and the ledger has {Say(full)}.");
            var revision = repository.OverviewUsageRevision;
            if (known is not null)
            {
                var changed = repository.ChangedOverviewSessions(seen, revision);
                Check(changed is not null, $"{what}: the ledger does not say whose usage has changed, and all of it has to be read again.");
                Check(changed!.SetEquals(concerned.Select(Who)), $"{what}: this concerns {string.Join(", ", concerned)}, and the ledger names {string.Join(", ", changed.Select(id => int.Parse(id[..8])).Order())}.");
                full = await repository.ReadOverviewCodexAsync(now, default, now.AddDays(1), known, changed, revision);
                Check(Say(full) == expected, $"{what}: the ledger has {expected}, and what was read by conversation comes to {Say(full)}.");
            }
            (known, seen) = (full, revision);
        }

        var (first, fifth) = (File(1), File(5));
        await Respond(first, "one", 100);
        await Is("the first conversation", "1:100");
        await Respond(File(2), "two", 200);
        await Is("another conversation begins", "1:100 2:200", 2);
        await Store(first, batch => batch.Compactions.Add(new("openai", "one", Who(1), "compacted", now, first.SourcePath, ++line)));
        await Is("a conversation is shortened", "1:100 2:200", 1);
        await Respond(File(1, page: 1), "three", 30);
        await Is("a conversation goes on in another file", "1:100 1:30 2:200", 1);
        await Respond(File(3), "one", 50, print: "a");
        await Is("a copy counts instead of the first one", "1:30 2:200 3:50", 1, 3);

        // An older counter takes its model from the response it was paired with, wherever that one stands.
        var at = await Count(4, 7);
        await Store(fifth, batch => batch.Pairs.Add(new("openai", "five", Who(4), at, ++line, fifth.SourcePath)));
        await Is("a counter waits for its response", "1:30 2:200 3:50 4:7?", 4, 5);
        await Respond(fifth, "five", 500);
        await Is("the response comes in another conversation", "1:30 2:200 3:50 4:7 5:500", 4, 5);
        at = await Count(4, 8);
        await Respond(File(6), "six", 600, turn: "turn", model: null);
        await Is("a response without a model", "1:30 2:200 3:50 4:7 4:8? 5:500 6:600?", 4, 6);
        await Store(fifth, batch => batch.Pairs.Add(new("openai", "six", Who(4), at, ++line, fifth.SourcePath)));
        await Is("a pair without a model", "1:30 2:200 3:50 4:7 4:8? 5:500 6:600?", 4, 5);
        await Store(fifth, batch => batch.TurnContexts.Add(new("turn", Who(6), "gpt-6.2-sol", null, start, fifth.SourcePath, ++line)));
        await Is("the turn names its model later", "1:30 2:200 3:50 4:7 4:8 5:500 6:600", 4, 5, 6);

        // Once a file has told about a response, the later counters of its conversation say nothing new.
        await Respond(Loose(7), "seven", 700);
        await Count(7, 9);
        await Is("a counter whose response is known", "1:30 2:200 3:50 4:7 4:8 5:500 6:600 7:700", 7);
        await Respond(Loose(8), "eight", 800);
        await Is("the file is another conversation's", "1:30 2:200 3:50 4:7 4:8 5:500 6:600 7:700 7:9? 8:800", 7, 8);

        // Too many to name: then nobody knows, and everything is read.
        await Store(fifth, batch =>
        {
            for (var n = 100; n < 140; n++) batch.Pairs.Add(new("openai", "pair-" + n, Who(n), at, ++line, fifth.SourcePath));
        });
        Check(repository.ChangedOverviewSessions(seen, repository.OverviewUsageRevision) is null, "Forty conversations at once are named one by one.");
        Console.WriteLine("PASS the OpenAI ledger names the conversations a batch can change");
    }
}
