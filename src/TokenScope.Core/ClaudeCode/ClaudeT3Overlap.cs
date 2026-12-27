using TokenScope.Core.Configuration;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Analytics;
using TokenScope.Core.Storage;

namespace TokenScope.Core.ClaudeCode;

/// <summary>
/// One T3 Code Claude turn, as the overlap with the native ledger needs it.
/// <see cref="RecordUuid"/> is the uuid of the assistant transcript line T3
/// names the turn by (<c>nativeTurnRef.nativeId</c>); <see cref="T3Tokens"/>
/// is the turn's main-agent usage as the T3 view totals it (input, which
/// already includes cached input and cache creation, plus output), null when
/// T3 recorded none.
/// </summary>
public sealed record ClaudeT3TurnRef(
    string? NativeSessionId,
    string? RecordUuid,
    DateTimeOffset? At,
    long? T3Tokens)
{
    /// <summary>Incomplete as reported by T3, even if it supplied both counters.</summary>
    public bool UsageIsPartial { get; init; }
}

/// <summary>
/// Overlap of the Claude page and the T3 page over one window (contract
/// overlap-coverage.md, basis "message_id"). A T3 turn is matched when the
/// line it names resolves to a stored main-agent response of the same
/// session; it then covers every main-agent response of that session after
/// the previous matched turn's response, up to and including its own.
/// <see cref="Confirmed"/>: tokens of spans whose full T3 input + output
/// agrees exactly with the native token total inside the window. The
/// other linked spans are reported separately in <see cref="Unverified"/>.
/// <see cref="T3Only"/>: T3 tokens of turns that match nothing
/// (turns without T3 usage are counted in
/// <see cref="UnmatchedTurnsWithoutUsage"/>, never as zero).
/// <see cref="NativeOnly"/>: native tokens in the window outside every
/// matched turn (sub-agents, sessions outside T3, turns T3 did not keep).
/// </summary>
public sealed record ClaudeOverlapTokens(
    long Confirmed,
    long T3Only,
    long NativeOnly,
    string Basis,
    int UnmatchedTurns)
{
    public ClaudeOverlapUnverified Unverified { get; init; } = new(new(0, 0), new(0, 0, 0, 0));
    public int MatchedTurns { get; init; }
    public int UnmatchedTurnsWithoutUsage { get; init; }
    public long NativeOnlySubagentTokens { get; init; }
    public long T3TokensOfMatchedTurns { get; init; }
    public string AccountScope => "all";
    public ClaudeMainAgentOverlap? MainAgent { get; init; }
    public int UnmatchedTurnsWithPartialUsage { get; init; }
}

/// <summary>Same-scope balance. T3Tokens excludes usage recovered from the native ledger.</summary>
public sealed record ClaudeMainAgentOverlap(
    long NativeTokens, long NativeOnly, long? T3Tokens,
    long NativeMessages, long NativeOnlyMessages, long ConfirmedMessages);

public sealed record ClaudeOverlapUnverified(
    ClaudeOverlapMissingT3Usage T3MissingUsage, ClaudeOverlapMismatch Mismatched);

public sealed record ClaudeOverlapMissingT3Usage(int Spans, long NativeTokens)
{
    public long NativeMessages { get; init; }
    public long T3Tokens { get; init; }
    public int SpansWithoutUsage { get; init; }
}

public sealed record ClaudeOverlapMismatch(int Spans, long NativeTokens, long T3Tokens, int AboveThresholdSpans)
{
    internal const int ThresholdPercent = 1;
    public long NativeMessages { get; init; }

    /// <summary>Material-discrepancy cutoff, not a tolerance for confirmed totals.</summary>
    public string Threshold => "1%";
}

internal static class ClaudeT3Overlap
{
    internal static readonly ClaudeUnavailable ReplayPending = new(
        "observations_missing", "Claude 转录尚在重放，部分回合的 message_id 映射未写入。");
    internal static async Task<object> ReadAsync(
        ClaudeCodeStore? store,
        IReadOnlyList<ClaudeT3TurnRef>? turns,
        DateTimeOffset? from,
        DateTimeOffset to,
        CancellationToken cancellationToken,
        ClaudePageLedger? kept = null)
    {
        if (store is null)
        {
            return new ClaudeUnavailable("observations_missing", "未接入 Claude 原生账本。");
        }
        if (turns is null)
        {
            return new ClaudeUnavailable("observations_missing", "T3 Claude 回合数据缺失或无法完整读取。");
        }

        try
        {
            var tokens = kept is not null && from is { } start ? kept.Overlap(turns, start, to)
                : await store.ComputeT3OverlapAsync(turns, from, to, cancellationToken);
            return tokens is not null ? tokens : new ClaudeUnavailable(
                "observations_missing", "Claude 转录尚未提供 assistant 记录 uuid 到 message_id 的映射。");
        }
        catch (SqliteException)
        {
            return new ClaudeUnavailable("observations_missing", "本次无法读取 Claude 账本的重叠证据。");
        }
    }
}

/// <summary>Reads the Claude turns of T3 Code's own state database, read-only.</summary>
public static class T3ClaudeTurnReader
{
    /// <summary>
    /// Every distinct claudeAgent turn from the installed T3 homes, except
    /// turns whose model evidence is DeepSeek (observed models first, the
    /// requested model only for a known DeepSeek channel when none was
    /// observed). Missing installations are skipped; missing or unreadable
    /// evidence returns null instead of treating an unobserved turn as
    /// native-only.
    /// </summary>
    public static async Task<IReadOnlyList<ClaudeT3TurnRef>?> ReadAsync(
        IEnumerable<string> t3Homes,
        CancellationToken cancellationToken, FixtureSources? fixture = null)
    {
        var turns = new Dictionary<(string? Session, string? Uuid, string? Projection), (ClaudeT3TurnRef Turn, int UsageRank)>();
        var evidence = new Dictionary<(string?, string?, string?), (bool Native, bool DeepSeek, bool Requested)>();
        var readable = false;
        foreach (var home in t3Homes.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var database = Path.Combine(home, "userdata", "statev2.sqlite");
            if ((fixture is not null && !fixture.AllowsSourcePath(database)) || !File.Exists(database))
            {
                if (Directory.Exists(home)) return null;
                continue;
            }

            try
            {
                await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                {
                    DataSource = fixture?.RequireProjectionPath(database) ?? database,
                    Mode = SqliteOpenMode.ReadOnly,
                    Pooling = false,
                    DefaultTimeout = 2
                }.ToString());
                await connection.OpenAsync(cancellationToken);
                await SqliteSession.ConfigureAsync(connection, cancellationToken);
                await using var command = connection.CreateCommand();
                command.CommandText =
                    """
                    SELECT turn.provider_turn_id, turn.started_at, turn.completed_at,
                        CASE WHEN json_valid(turn.payload_json)
                            THEN json_extract(turn.payload_json, '$.turnTokenUsage') END,
                        CASE WHEN json_valid(turn.payload_json)
                            THEN json_extract(turn.payload_json, '$.nativeTurnRef.nativeId') END,
                        CASE WHEN json_valid(thread.payload_json)
                            THEN json_extract(thread.payload_json, '$.nativeThreadRef.nativeId') END,
                        CASE WHEN json_valid(turn.payload_json)
                            THEN json_extract(turn.payload_json, '$.model') END,
                        CASE WHEN json_valid(run.payload_json)
                            THEN json_extract(run.payload_json, '$.modelSelection.model') END,
                        thread.provider_instance_id
                    FROM orchestration_v2_projection_provider_turns AS turn
                    JOIN orchestration_v2_projection_provider_threads AS thread
                        ON thread.provider_thread_id = turn.provider_thread_id
                    LEFT JOIN orchestration_v2_projection_run_attempts AS attempt
                        ON attempt.attempt_id = turn.run_attempt_id
                    LEFT JOIN orchestration_v2_projection_runs AS run
                        ON run.run_id = attempt.run_id
                    WHERE thread.driver = 'claudeAgent'
                    ORDER BY turn.rowid;
                    """;
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    var usageJson = Text(reader, 3);
                    var at = Time(Text(reader, 2)) ?? Time(Text(reader, 1));
                    var session = Text(reader, 5);
                    var uuid = Text(reader, 4);
                    var observed = Text(reader, 6);
                    var (tokens, usageRank, partial) = MainAgentUsage(usageJson, out var hasModel, out var deepSeek);
                    var key = session is not null && uuid is not null
                        ? (session, uuid, (string?)null)
                        : ((string?)null, (string?)null, reader.GetString(0));

                    var priorEvidence = evidence.GetValueOrDefault(key);
                    evidence[key] = (priorEvidence.Native || hasModel || !string.IsNullOrWhiteSpace(observed),
                        priorEvidence.DeepSeek || deepSeek || DeepSeekUsage.IsModel(observed),
                        priorEvidence.Requested || (DeepSeekUsage.Channel(Text(reader, 8)) != "unknown" &&
                            DeepSeekUsage.IsModel(Text(reader, 7))));

                    // The T3 page also prefers the most complete projection
                    // and then the latest copy of the same native turn.
                    if (!turns.TryGetValue(key, out var prior) || usageRank > prior.UsageRank
                        || (usageRank == prior.UsageRank && Nullable.Compare(at, prior.Turn.At) > 0))
                        turns[key] = (new ClaudeT3TurnRef(session, uuid, at, tokens) { UsageIsPartial = partial }, usageRank);
                }

                readable = true;
            }
            catch (Exception exception) when (exception is SqliteException
                                                  or IOException
                                                  or UnauthorizedAccessException)
            {
                return null;
            }
        }

        // Resolve evidence across restored copies before classifying the turn.
        return readable ? turns.Where(pair =>
        {
            var model = evidence[pair.Key];
            return !(model.Native ? model.DeepSeek : model.Requested);
        }).Select(pair => pair.Value.Turn).ToArray() : null;
    }

    /// <summary>The T3 view's own total: input (cache included) + output, main-agent scope only.</summary>
    private static (long? Tokens, int Rank, bool Partial) MainAgentUsage(string? json,
        out bool hasModel, out bool deepSeek)
    {
        hasModel = deepSeek = false;
        if (json is null)
        {
            return (null, 0, false);
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("models", out var models)
                && models.ValueKind == JsonValueKind.Array)
            {
                foreach (var model in models.EnumerateArray())
                {
                    if (model.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(model.GetString())) continue;
                    hasModel = true;
                    deepSeek |= DeepSeekUsage.IsModel(model.GetString());
                }
            }
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("usageScope", out var scope)
                || scope.ValueKind != JsonValueKind.String
                || scope.GetString() != "main_agent"
                || (root.TryGetProperty("usageStatus", out var statusValue)
                    && statusValue.ValueKind == JsonValueKind.String
                    && statusValue.GetString() == "unavailable"))
            {
                return (null, 0, false);
            }

            long? Counter(string name) =>
                root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
                && value.TryGetInt64(out var number) && number >= 0
                    ? number
                    : null;
            var input = Counter("inputTokens");
            var output = Counter("outputTokens");
            var rank = input is not null && output is not null
                && root.TryGetProperty("usageStatus", out var status)
                && status.ValueKind == JsonValueKind.String && status.GetString() == "complete" ? 2
                : input is not null || output is not null || Counter("cachedInputTokens") is not null
                    || Counter("cacheCreationTokens") is not null || Counter("reasoningTokens") is not null ? 1 : 0;
            return (Total(input, output), rank, rank == 1);
        }
        catch (JsonException)
        {
            return (null, 0, false);
        }
    }

    internal static long? Total(long? input, long? output) =>
        input is null && output is null ? null : (input ?? 0) + (output ?? 0);

    private static string? Text(SqliteDataReader reader, int index) =>
        reader.IsDBNull(index) ? null : reader.GetValue(index) as string;

    private static DateTimeOffset? Time(string? value) =>
        DateTimeOffset.TryParse(
            value,
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
            out var parsed)
            ? parsed
            : null;
}
