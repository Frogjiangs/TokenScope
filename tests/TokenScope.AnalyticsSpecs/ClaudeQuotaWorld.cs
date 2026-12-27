using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.ClaudeCode;

/// <summary>
/// Made-up accounts whose event lines and config files take the real way:
/// parser, append-only store, verdicts, published pools. It uses nothing that
/// an older TokenScope lacks, so the same cases measure the rule before too.
/// </summary>
internal sealed class ClaudeQuotaWorld : IAsyncDisposable
{
    internal sealed record Login(string Id, string Org, string Instance)
    {
        public string Key => ClaudeQuotaSignalKeys.Hash(Id)!;
    }

    internal readonly record struct Window(double Percent, DateTimeOffset? Reset);

    /// <summary>What a provider answers: the five-hour window, the week and the week of one model.</summary>
    internal sealed record Answer(Window? Five, Window? Week, Window? Scoped = null);

    internal static readonly Login A = new("11111111-1111-4111-8111-111111111111", "aaaaaaaa-1111-4111-8111-111111111111", "one");
    internal static readonly Login B = new("22222222-2222-4222-8222-222222222222", "bbbbbbbb-2222-4222-8222-222222222222", "two");

    private readonly DirectoryInfo _root;
    private readonly bool _kept;
    private readonly List<(string? Line, byte[]? Config, string Label, DateTimeOffset At)> _sources = [];
    private readonly List<ClaudeQuotaLink> _links = [];
    private ClaudeQuotaIdentities _identities = new();
    private int _events;

    private ClaudeQuotaWorld(string? directory)
    {
        _kept = directory != null;
        _root = directory != null ? Directory.CreateDirectory(directory) : Directory.CreateTempSubdirectory("ts-claude-world-");
        Store = new ClaudeQuotaSignalStore(Database);
    }

    public ClaudeQuotaSignalStore Store { get; private set; }
    public string Database => Path.Combine(_root.FullName, "claude-code.db");
    /// <summary>Only collect what is added. The next restart stores all of it at once.</summary>
    public bool Deferred { get; set; }
    /// <summary>Events that another process has stored: numbers go on behind them.</summary>
    public void Skip(int events) => _events += events;

    /// <summary>A directory that is named goes on with its database and is kept.</summary>
    public static async Task<ClaudeQuotaWorld> CreateAsync(string? directory = null)
    {
        var world = new ClaudeQuotaWorld(directory);
        await world.Store.InitializeAsync();
        return world;
    }

    /// <summary>One line of the T3 provider log. It says which instance answered, not which login.</summary>
    public Task<string> EventAsync(string instance, DateTimeOffset at, string window, double percent, DateTimeOffset reset)
    {
        var written = at.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
        var ratio = (Math.Floor(percent) / 100).ToString("0.00", CultureInfo.InvariantCulture);
        var seconds = reset.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        return AddAsync($"[{written}] NTIVE: {{\"provider\":\"claudeAgent\",\"protocol\":\"claude-agent-sdk.query\",\"kind\":\"protocol\","
            + $"\"providerSessionId\":\"provider-session:provider-instance:{instance}:thread:t%3Ax:session-{instance}\","
            + "\"event\":{\"direction\":\"incoming\",\"stage\":\"decoded\",\"payload\":{\"type\":\"rate_limit_event\","
            + $"\"rate_limit_info\":{{\"status\":\"allowed\",\"resetsAt\":{seconds},\"rateLimitType\":\"{window}\","
            + $"\"unifiedWindows\":{{\"{window}\":{{\"utilization\":{ratio},\"resetsAt\":{seconds},\"status\":\"allowed\"}}}}}},"
            + $"\"uuid\":\"event-{++_events}\",\"session_id\":\"session-{instance}\",\"written_at\":\"{written}\"}}}}}}", null, instance, at);
    }

    /// <summary>The usage that a config directory cached. It names the login; <paramref name="label"/> is the directory.</summary>
    public Task<string> FileAsync(string label, Login named, DateTimeOffset at, Answer answer)
    {
        static string Text(double value) => value.ToString("0.0", CultureInfo.InvariantCulture);
        static string Time(DateTimeOffset? reset) => reset is { } value
            ? "\"" + value.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.ffffff", CultureInfo.InvariantCulture) + "+00:00\"" : "null";
        static string Plain(Window? window) => window is { } w
            ? $"{{\"utilization\":{Math.Ceiling(w.Percent)},\"utilization_precise\":{Text(w.Percent)},\"resets_at\":{Time(w.Reset)}}}" : "null";
        var limits = answer.Scoped is { } scoped
            ? $"{{\"kind\":\"weekly_scoped\",\"group\":\"weekly\",\"percent\":{Math.Ceiling(scoped.Percent)},\"severity\":\"normal\",\"resets_at\":{Time(scoped.Reset)},"
                + $"\"scope\":{{\"model\":{{\"id\":null,\"display_name\":\"Fable\"}},\"surface\":null}},\"is_active\":true,\"percent_precise\":{Text(scoped.Percent)}}}"
            : "";
        var ms = at.ToUnixTimeMilliseconds();
        return AddAsync(null, Encoding.UTF8.GetBytes(
            $"{{\"oauthAccount\":{{\"accountUuid\":\"{named.Id}\",\"organizationUuid\":\"{named.Org}\",\"organizationType\":\"claude_max\","
            + $"\"organizationRateLimitTier\":\"default_claude_max_20x\",\"profileFetchedAt\":{ms}}},"
            + $"\"cachedUsageUtilization\":{{\"fetchedAtMs\":{ms},\"accountUuid\":\"{named.Id}\",\"utilization\":{{"
            + $"\"five_hour\":{Plain(answer.Five)},\"seven_day\":{Plain(answer.Week)},\"limits\":[{limits}]}}}}}}"), label, at);
    }

    private async Task<string> AddAsync(string? line, byte[]? config, string label, DateTimeOffset at)
    {
        _sources.Add((line, config, label, at));
        var (record, link) = Read(line, config, label, at);
        if (!Deferred) await Store.InsertAsync([record]);
        if (link != null) _links.Add(link);
        return record.Observation.ObservationKey;
    }

    private (ClaudeQuotaRecord Record, ClaudeQuotaLink? Link) Read(string? line, byte[]? config, string label, DateTimeOffset at)
    {
        if (line != null)
            return (ClaudeQuotaSignalRecords.FromRateLimitEvent(ClaudeQuotaSignalParsers.ParseT3LogLine(line, _identities)
                ?? throw new InvalidOperationException("The event fixture was not recognized."), ClaudeQuotaSources.T3ProviderLog, "events.log", at), null);
        var snapshot = ClaudeQuotaSignalParsers.ParseClaudeConfig(config!, _identities)
            ?? throw new InvalidOperationException("The config fixture was not recognized.");
        // As the collector does: the default directory never links an instance to a login.
        return (ClaudeQuotaSignalRecords.FromConfigSnapshot(snapshot, label, null, at)!, label.StartsWith("t3:", StringComparison.Ordinal)
            ? new ClaudeQuotaLink(label[3..], snapshot.CachedAccountHash!, snapshot.OauthOrgHash!, at, "claude_json_snapshot") : null);
    }

    public Task ResolveAsync(DateTimeOffset now) => Store.ResolveAsync(_identities, [.. _links], [], [], now, default);

    /// <summary>A new process: nothing in memory is left, the logs and files are read again.</summary>
    public async Task RestartAsync(DateTimeOffset now, bool emptyDatabase = false)
    {
        SqliteConnection.ClearAllPools();
        _identities = new();
        _links.Clear();
        if (emptyDatabase) _database++;
        Store = new ClaudeQuotaSignalStore(emptyDatabase ? Path.Combine(_root.FullName, $"again-{_database}.db") : Database);
        await Store.InitializeAsync();
        var records = new List<ClaudeQuotaRecord>();
        foreach (var (line, config, label, at) in emptyDatabase ? Enumerable.Reverse(_sources) : _sources)
        {
            var (record, link) = Read(line, config, label, at);
            records.Add(record);
            if (link != null) _links.Add(link);
        }
        await Store.InsertAsync(records);
        await ResolveAsync(now);
    }
    private int _database;

    public bool Counts(string key, Login login) =>
        Store.Resolutions[key] is { Reason: null } verdict && verdict.Account == login.Key;

    public string? Refusal(string key) => Store.Resolutions[key].Reason;
    public string Check(string key) => Store.Resolutions[key].Check;

    public Dictionary<string, string> Verdicts() => Store.Resolutions.ToDictionary(x => x.Key, x => x.Value.ToString());

    /// <summary>The reading that the page shows for this account.</summary>
    public ClaudeNativePool? Shown(Login login, string scope) => Store.CapturePools().Accounts
        .FirstOrDefault(a => a.Matches(ClaudeQuotaSignalKeys.Digest(login.Id)))?.Pools.FirstOrDefault(p => p.LimitScope == scope);

    /// <summary>What the page can say about newer readings; an older TokenScope has nothing.</summary>
    public JsonElement? Waiting(Login login, string scope) => Shown(login, scope) is { } pool
        && JsonSerializer.SerializeToElement(pool).TryGetProperty("Held", out var held) ? held : null;

    public async Task<string> ScalarAsync(string sql)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Database, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture)!;
    }

    public async ValueTask DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        if (!_kept) await Task.Run(() => _root.Delete(recursive: true));
    }
}
