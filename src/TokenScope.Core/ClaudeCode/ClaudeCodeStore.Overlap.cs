using Microsoft.Data.Sqlite;
using TokenScope.Core.Analytics;

namespace TokenScope.Core.ClaudeCode;

/// <summary>The stored response a line of a transcript belongs to.</summary>
internal readonly record struct ClaudeNamedResponse(string Session, DateTimeOffset At, bool DeepSeek);

public sealed partial class ClaudeCodeStore
{
    /// <summary>
    /// Overlap of the T3 turns with the stored responses over [from, to), on
    /// message ids (see <see cref="ClaudeOverlapTokens"/>). Read-only.
    /// </summary>
    internal async Task<ClaudeOverlapTokens?> ComputeT3OverlapAsync(
        IReadOnlyList<ClaudeT3TurnRef> turns,
        DateTimeOffset? from,
        DateTimeOffset to,
        CancellationToken cancellationToken)
    {
        bool InWindow(DateTimeOffset at) => (from is null || at >= from) && at < to;

        await using var connection = await OpenAsync(cancellationToken);
        // Use one read snapshot for the ids, spans and ledger total while
        // the collector is appending. The only writes target temp tables.
        await using var transaction = connection.BeginTransaction(deferred: true);
        await using (var observed = connection.CreateCommand())
        {
            observed.Transaction = transaction;
            observed.CommandText = "SELECT 1 FROM cc_record_uuids LIMIT 1;";
            if (await observed.ExecuteScalarAsync(cancellationToken) is null)
            {
                return null;
            }
        }

        // 1. The lines T3 names, resolved to stored responses.
        var named = turns
            .Where(static turn => turn.RecordUuid is not null)
            .Select(static turn => turn.RecordUuid!)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var responseOf = new Dictionary<string, ClaudeNamedResponse>(StringComparer.Ordinal);
        await using (var table = connection.CreateCommand())
        {
            table.Transaction = transaction;
            table.CommandText =
                """
                CREATE TEMP TABLE IF NOT EXISTS overlap_uuids (uuid TEXT PRIMARY KEY);
                DELETE FROM temp.overlap_uuids;
                CREATE TEMP TABLE IF NOT EXISTS overlap_sessions (session_id TEXT PRIMARY KEY);
                DELETE FROM temp.overlap_sessions;
                """;
            await table.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = "INSERT OR IGNORE INTO temp.overlap_uuids (uuid) VALUES ($uuid);";
            var parameter = insert.Parameters.Add(new SqliteParameter("$uuid", DBNull.Value));
            foreach (var uuid in named)
            {
                parameter.Value = uuid;
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        await using (var resolve = connection.CreateCommand())
        {
            resolve.Transaction = transaction;
            resolve.CommandText =
                """
                SELECT links.uuid, messages.session_id, messages.observed_at, messages.model
                FROM temp.overlap_uuids AS wanted
                JOIN cc_record_uuids AS links ON links.uuid = wanted.uuid
                JOIN cc_messages AS messages ON messages.message_key = links.message_key
                WHERE messages.is_sidechain = 0;
                """;
            await using var reader = await resolve.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                responseOf[reader.GetString(0)] = new(reader.GetString(1), ParseTime(reader.GetString(2)),
                    DeepSeekUsage.IsModel(reader.GetString(3)));
            }
        }

        // 2. Main-agent responses of every session a matched turn belongs to.
        var sessions = responseOf.Values.Where(static value => !value.DeepSeek)
            .Select(static value => value.Session).Distinct(StringComparer.Ordinal).ToArray();
        await using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = "INSERT OR IGNORE INTO temp.overlap_sessions (session_id) VALUES ($session);";
            var parameter = insert.Parameters.Add(new SqliteParameter("$session", DBNull.Value));
            foreach (var session in sessions)
            {
                parameter.Value = session;
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        var mainBySession = new Dictionary<string, List<(DateTimeOffset At, long Tokens)>>(StringComparer.Ordinal);
        await using (var load = connection.CreateCommand())
        {
            load.Transaction = transaction;
            load.CommandText =
                $"""
                SELECT messages.session_id, messages.observed_at,
                       messages.input_tokens + messages.output_tokens + messages.cache_write_5m_tokens
                           + messages.cache_write_1h_tokens + messages.cache_read_tokens
                FROM cc_messages AS messages
                JOIN temp.overlap_sessions USING(session_id)
                WHERE messages.is_sidechain = 0
                  AND {DeepSeekUsage.ClaudeOnly("messages.model")};
                """;
            await using var reader = await load.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var session = reader.GetString(0);
                if (!mainBySession.TryGetValue(session, out var list))
                {
                    list = [];
                    mainBySession[session] = list;
                }

                list.Add((ParseTime(reader.GetString(1)), reader.GetInt64(2)));
            }
        }

        (long Tokens, long SubagentTokens, long MainMessages) totals;
        await using (var window = connection.CreateCommand())
        {
            window.Transaction = transaction;
            window.CommandText =
                $"""
                SELECT COALESCE(SUM(input_tokens + output_tokens + cache_write_5m_tokens
                           + cache_write_1h_tokens + cache_read_tokens), 0),
                       COALESCE(SUM(CASE WHEN is_sidechain <> 0 THEN input_tokens + output_tokens
                           + cache_write_5m_tokens + cache_write_1h_tokens + cache_read_tokens ELSE 0 END), 0),
                       COUNT(*) FILTER (WHERE is_sidechain = 0)
                FROM cc_messages
                WHERE ($from IS NULL OR observed_at >= $from) AND observed_at < $to
                  AND {DeepSeekUsage.ClaudeOnly("cc_messages.model")};
                """;
            // Ledger timestamps are whole milliseconds. Both comparisons use
            // the first representable instant >= the actual (possibly sub-ms) bound.
            static string Bound(DateTimeOffset at) =>
                Format(at.AddTicks(TimeSpan.TicksPerMillisecond - 1));
            AddParameter(window, "$from", from is { } start ? Bound(start) : null);
            AddParameter(window, "$to", Bound(to));
            await using var reader = await window.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            totals = (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2));
        }

        await transaction.CommitAsync(cancellationToken);
        return CompareWithT3(turns, from, to, totals,
            line => responseOf.TryGetValue(line, out var response) && (response.DeepSeek || mainBySession.ContainsKey(response.Session))
                ? response : null,
            (session, after, through) =>
            {
                long tokens = 0, messages = 0;
                foreach (var item in mainBySession[session])
                    if ((after is null || item.At > after) && item.At <= through && InWindow(item.At))
                    {
                        tokens += item.Tokens;
                        messages++;
                    }
                return (tokens, messages);
            });
    }

    /// <summary>
    /// Walks each session's turns in order and gives each matched turn the responses since the previous matched
    /// turn's response.
    /// </summary>
    /// <param name="window">All of [from, to), main agent and sub-agents.</param>
    /// <param name="find">The main response a line belongs to.</param>
    /// <param name="used">What a session's main responses used inside [from, to), after one instant and through another.</param>
    internal static ClaudeOverlapTokens CompareWithT3(
        IReadOnlyList<ClaudeT3TurnRef> turns,
        DateTimeOffset? from,
        DateTimeOffset to,
        (long Tokens, long SubagentTokens, long MainMessages) window,
        Func<string, ClaudeNamedResponse?> find,
        Func<string, DateTimeOffset?, DateTimeOffset, (long Tokens, long Messages)> used)
    {
        var (windowTokens, windowSubagentTokens, mainMessages) = window;
        long confirmed = 0;
        long confirmedMessages = 0, missingT3Messages = 0, mismatchMessages = 0;
        long missingT3NativeTokens = 0, mismatchNativeTokens = 0, mismatchT3Tokens = 0;
        long missingT3KnownTokens = 0;
        var missingT3Spans = 0;
        var missingT3WithoutUsage = 0;
        var mismatchedSpans = 0;
        var aboveThresholdSpans = 0;
        var matched = 0;
        var unmatched = 0;
        var unmatchedWithoutUsage = 0;
        var unmatchedWithPartialUsage = 0;
        long t3Only = 0;
        long t3Matched = 0;
        foreach (var group in turns.GroupBy(static turn => turn.NativeSessionId ?? string.Empty, StringComparer.Ordinal))
        {
            DateTimeOffset? previous = null;
            foreach (var turn in group.OrderBy(static turn => turn.At ?? DateTimeOffset.MinValue))
            {
                var named = turn.RecordUuid is { } line ? find(line) : null;
                if (named is { DeepSeek: true } other && other.Session == group.Key)
                {
                    if (previous is null || other.At > previous) previous = other.At;
                    continue;
                }
                var inWindow = turn.At is { } at && (from is null || at >= from) && at < to;
                if (named is { DeepSeek: false } response && response.Session == turn.NativeSessionId)
                {
                    if (inWindow)
                    {
                        matched++;
                        t3Matched += turn.T3Tokens ?? 0;
                        var (nativeTokens, nativeMessages) = used(response.Session, previous, response.At);
                        if (turn.T3Tokens is not { } observed || turn.UsageIsPartial)
                        {
                            missingT3Spans++;
                            missingT3NativeTokens += nativeTokens;
                            missingT3Messages += nativeMessages;
                            if (turn.T3Tokens is { } known) missingT3KnownTokens += known;
                            else missingT3WithoutUsage++;
                        }
                        else if (nativeMessages != 0 && observed == nativeTokens)
                        {
                            confirmed += nativeTokens;
                            confirmedMessages += nativeMessages;
                        }
                        else
                        {
                            mismatchedSpans++;
                            mismatchMessages += nativeMessages;
                            mismatchNativeTokens += nativeTokens;
                            mismatchT3Tokens += observed;
                            // Even a sub-1% difference is unverified. Count
                            // differences above 1% (native denominator) separately.
                            if (Math.Abs((decimal)observed - nativeTokens) * 100
                                > (decimal)nativeTokens * ClaudeOverlapMismatch.ThresholdPercent)
                                aboveThresholdSpans++;
                        }
                    }

                    // Out-of-order references must not move a span's anchor
                    // backwards and recount its native messages in a later span.
                    if (previous is null || response.At > previous) previous = response.At;
                    continue;
                }

                if (!inWindow)
                {
                    continue;
                }

                unmatched++;
                if (turn.T3Tokens is { } tokens)
                {
                    t3Only += tokens;
                    if (turn.UsageIsPartial) unmatchedWithPartialUsage++;
                }
                else
                {
                    unmatchedWithoutUsage++;
                }
            }
        }

        var nativeOnly = windowTokens - confirmed - missingT3NativeTokens - mismatchNativeTokens;
        var allMissing = matched + unmatched > 0 && matched + unmatched == missingT3WithoutUsage + unmatchedWithoutUsage;
        return new ClaudeOverlapTokens(confirmed, t3Only, nativeOnly, "message_id", unmatched)
        {
            MainAgent = new ClaudeMainAgentOverlap(
                windowTokens - windowSubagentTokens, nativeOnly - windowSubagentTokens,
                allMissing ? null : t3Only + t3Matched, mainMessages,
                mainMessages - confirmedMessages - missingT3Messages - mismatchMessages, confirmedMessages),
            Unverified = new ClaudeOverlapUnverified(
                new ClaudeOverlapMissingT3Usage(missingT3Spans, missingT3NativeTokens)
                {
                    NativeMessages = missingT3Messages,
                    T3Tokens = missingT3KnownTokens,
                    SpansWithoutUsage = missingT3WithoutUsage
                },
                new ClaudeOverlapMismatch(mismatchedSpans, mismatchNativeTokens, mismatchT3Tokens, aboveThresholdSpans)
                {
                    NativeMessages = mismatchMessages
                }),
            MatchedTurns = matched,
            UnmatchedTurnsWithoutUsage = unmatchedWithoutUsage,
            UnmatchedTurnsWithPartialUsage = unmatchedWithPartialUsage,
            NativeOnlySubagentTokens = windowSubagentTokens,
            T3TokensOfMatchedTurns = t3Matched
        };
    }
}
