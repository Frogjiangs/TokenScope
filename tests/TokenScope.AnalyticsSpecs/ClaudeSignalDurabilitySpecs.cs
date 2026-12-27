using System.Text;
using Microsoft.Data.Sqlite;
using TokenScope.Core.ClaudeCode;

/// <summary>
/// Claude overwrites <c>.claude.json</c> with every fetch, and a pass sees an
/// account link once. Neither can be read again after a power loss, so both
/// must be flushed by their own commit. A log batch carries its cursor and is
/// simply read again, so it must not pay for a flush.
/// </summary>
internal static class ClaudeSignalDurabilitySpecs
{
    private const long Normal = 1;
    private const long Full = 2;
    private static readonly DateTimeOffset At = new(2026, 12, 21, 7, 0, 0, TimeSpan.Zero);

    public static async Task RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("ts-claude-durable-");
        try
        {
            await ConfigReadingsAsync(Path.Combine(root.FullName, "readings.db"));
            await AccountLinksAsync(Path.Combine(root.FullName, "links.db"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }

    private static async Task ConfigReadingsAsync(string path)
    {
        // The usage store turns the write-ahead log on; the signals share its file.
        await new ClaudeCodeStore(path).InitializeAsync();
        var store = new ClaudeQuotaSignalStore(path);
        await store.InitializeAsync();
        var snapshot = ClaudeQuotaSignalParsers.ParseClaudeConfig(Encoding.UTF8.GetBytes(Config))
            ?? throw new InvalidOperationException("The config fixture was not recognized.");
        var usage = ClaudeQuotaSignalRecords.FromConfigSnapshot(snapshot, "t3:school", null, At)!;
        var profile = ClaudeQuotaSignalRecords.FromProfile(snapshot, "t3:school", At)!;

        await store.InsertBatchAsync([], "spec.log", "1", default);
        Check(await LevelAsync(path) == Normal, "A log batch that can be read again forced a flush.");

        var added = await store.InsertAsync([usage]);
        Check(added.Observations == 1 && added.Readings > 0, "The config reading was not stored.");
        Check(await LevelAsync(path) == Full, "A config reading was committed without a flush.");
        var written = LogLength(path);
        added = await store.InsertAsync([usage]);
        Check(added.Observations == 0 && LogLength(path) == written,
            "Seeing the same config reading again wrote pages, so every pass would flush.");

        await store.InsertBatchAsync([], "spec.log", "2", default);
        Check(await LevelAsync(path) == Normal, "The flush of a config reading stayed on for the next log batch.");

        added = await store.InsertAsync([profile]);
        Check(added.Observations == 1 && await LevelAsync(path) == Full, "A config profile was committed without a flush.");
    }

    private static async Task AccountLinksAsync(string path)
    {
        await new ClaudeCodeStore(path).InitializeAsync();
        var store = new ClaudeQuotaSignalStore(path);
        await store.InitializeAsync();
        var identities = new ClaudeQuotaIdentities();
        var links = new List<ClaudeQuotaLink>
        {
            new("school", identities.Account("11111111-1111-4111-8111-111111111111")!,
                identities.Organization("22222222-2222-4222-8222-222222222222")!, At, "claude_json_snapshot")
        };
        Check(await LevelAsync(path) == Normal, "The store did not start from its usual setting.");
        Check(await store.ResolveAsync(identities, links, [], [], At, default), "The account link was not stored.");
        Check(await LevelAsync(path) == Full, "An account link was committed without a flush.");
        var written = LogLength(path);
        await store.ResolveAsync(identities, links, [], [], At.AddMinutes(1), default);
        Check(LogLength(path) == written, "Seeing the same account link again wrote pages, so every pass would flush.");
    }

    // The store returns its connection to the pool. The same connection string
    // gets that connection back, with the setting its last commit used.
    private static async Task<long> LevelAsync(string path)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate, Cache = SqliteCacheMode.Default, Pooling = true
        }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA synchronous;";
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static long LogLength(string path) => new FileInfo(path + "-wal").Length;

    private static readonly string Config =
        "{\"oauthAccount\":{\"accountUuid\":\"11111111-1111-4111-8111-111111111111\","
        + "\"organizationUuid\":\"22222222-2222-4222-8222-222222222222\",\"organizationType\":\"claude_max\","
        + "\"organizationRateLimitTier\":\"default_claude_max_20x\",\"profileFetchedAt\":" + At.ToUnixTimeMilliseconds() + "},"
        + "\"cachedUsageUtilization\":{\"fetchedAtMs\":" + At.ToUnixTimeMilliseconds()
        + ",\"accountUuid\":\"11111111-1111-4111-8111-111111111111\",\"utilization\":{"
        + "\"five_hour\":{\"utilization\":4,\"utilization_precise\":3.6,\"resets_at\":\"2026-12-21T10:00:00.231753+00:00\"},"
        + "\"seven_day\":{\"utilization\":22,\"utilization_precise\":21.2,\"resets_at\":\"2026-12-23T17:00:00.231753+00:00\"}}}}";

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
