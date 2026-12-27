using System.Globalization;
using System.Text;
using TokenScope.Core.Domain;

namespace TokenScope.Core.Storage;

public sealed partial class TelemetryRepository
{
    private const int MaximumDerivedTitleCharacters = 60;
    private const int MaximumStoredSessionTitleCharacters = 256;
    private const string AgentsInstructionsPrefix = "# AGENTS.md instructions for ";
    private const string FilesMentionedPrefix = "# Files mentioned by the user:";
    private const string FilesRequestHeading = "## My request for Codex:";
    private const string InstructionsOpeningTag = "<INSTRUCTIONS>";
    private const string InstructionsClosingTag = "</INSTRUCTIONS>";
    private static readonly char[] TitleLineSeparators = ['\r', '\n'];
    private static readonly (string OpeningTag, string ClosingTag)[] SyntheticTitleEnvelopes =
    [
        (InstructionsOpeningTag, InstructionsClosingTag),
        ("<recommended_plugins>", "</recommended_plugins>"),
        ("<environment_context>", "</environment_context>"),
        ("<in-app-browser-context>", "</in-app-browser-context>"),
        ("<codex_internal_context>", "</codex_internal_context>"),
        ("<app-context>", "</app-context>")
    ];

    private static string? DeriveSessionTitle(string? content)
    {
        if (string.IsNullOrEmpty(content))
        {
            return null;
        }

        content = StripSyntheticTitlePrefix(content);
        if (content is null)
        {
            return null;
        }

        var lineStart = 0;
        while (lineStart <= content.Length)
        {
            var lineEnd = lineStart;
            while (lineEnd < content.Length
                   && content[lineEnd] is not '\r' and not '\n')
            {
                lineEnd++;
            }

            var title = CollapseTitleLine(content[lineStart..lineEnd]);
            if (title is not null)
            {
                return title;
            }

            if (lineEnd >= content.Length)
            {
                break;
            }

            lineStart = lineEnd + 1;
            if (content[lineEnd] == '\r'
                && lineStart < content.Length
                && content[lineStart] == '\n')
            {
                lineStart++;
            }
        }

        return null;
    }

    private static string? StripSyntheticTitlePrefix(string content)
    {
        var candidate = content.TrimStart();
        while (candidate.Length > 0)
        {
            if (TryStripAgentsInstructions(candidate, out var remainder)
                || TryStripKnownXmlEnvelope(candidate, out remainder)
                || TryStripFilesMentionedEnvelope(candidate, out remainder))
            {
                candidate = remainder.TrimStart();
                continue;
            }

            return candidate;
        }

        return null;
    }

    private static bool TryStripAgentsInstructions(string content, out string remainder)
    {
        remainder = content;
        if (!content.StartsWith(AgentsInstructionsPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        var lineEnd = content.IndexOfAny(TitleLineSeparators);
        if (lineEnd < 0)
        {
            return false;
        }

        var heading = content[..lineEnd].TrimEnd();
        if (heading.Length <= AgentsInstructionsPrefix.Length)
        {
            return false;
        }

        var afterHeading = content[(lineEnd + 1)..].TrimStart();
        return TryStripLeadingXmlEnvelope(
            afterHeading,
            InstructionsOpeningTag,
            InstructionsClosingTag,
            out remainder);
    }

    private static bool TryStripKnownXmlEnvelope(string content, out string remainder)
    {
        foreach (var envelope in SyntheticTitleEnvelopes)
        {
            if (TryStripLeadingXmlEnvelope(
                    content,
                    envelope.OpeningTag,
                    envelope.ClosingTag,
                    out remainder))
            {
                return true;
            }
        }

        remainder = content;
        return false;
    }

    private static bool TryStripLeadingXmlEnvelope(
        string content,
        string openingTag,
        string closingTag,
        out string remainder)
    {
        remainder = content;
        if (!content.StartsWith(openingTag, StringComparison.Ordinal))
        {
            return false;
        }

        var closingIndex = content.IndexOf(
            closingTag,
            openingTag.Length,
            StringComparison.Ordinal);
        if (closingIndex < 0)
        {
            return false;
        }

        remainder = content[(closingIndex + closingTag.Length)..];
        return true;
    }

    private static bool TryStripFilesMentionedEnvelope(
        string content,
        out string remainder)
    {
        remainder = content;
        if (!content.StartsWith(FilesMentionedPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        var requestIndex = content.IndexOf(
            FilesRequestHeading,
            FilesMentionedPrefix.Length,
            StringComparison.Ordinal);
        if (requestIndex < 0
            || (requestIndex > 0
                && content[requestIndex - 1] is not ('\r' or '\n')))
        {
            remainder = string.Empty;
            return true;
        }

        remainder = content[(requestIndex + FilesRequestHeading.Length)..];
        return true;
    }

    private static string? CollapseTitleLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return null;
        }

        var title = new StringBuilder(Math.Min(line.Length, MaximumDerivedTitleCharacters));
        var elements = StringInfo.GetTextElementEnumerator(line);
        var characterCount = 0;
        var pendingSpace = false;

        while (elements.MoveNext())
        {
            var element = elements.GetTextElement();
            if (string.IsNullOrWhiteSpace(element))
            {
                pendingSpace = characterCount > 0;
                continue;
            }

            if (pendingSpace)
            {
                if (characterCount >= MaximumDerivedTitleCharacters)
                {
                    break;
                }

                title.Append(' ');
                characterCount++;
                pendingSpace = false;
            }

            if (characterCount >= MaximumDerivedTitleCharacters)
            {
                break;
            }

            title.Append(element);
            characterCount++;
        }

        return title.Length == 0 ? null : title.ToString();
    }

    public async Task<SessionTitleCoverageSnapshot> GetOfficialSessionTitleCoverageAsync(
        string provider,
        string officialSource,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(officialSource);

        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            SELECT
                COUNT(*) AS eligible_root_sessions,
                COALESCE(
                    SUM(
                        CASE
                            WHEN NULLIF(TRIM(titles.official_title), '') IS NOT NULL
                             AND titles.official_source = $official_source
                                THEN 1
                            ELSE 0
                        END),
                    0) AS official_title_sessions
            FROM sessions
            LEFT JOIN session_titles AS titles
              ON titles.provider = sessions.provider
             AND titles.session_id = sessions.session_id
            WHERE sessions.provider = $provider
              AND sessions.quality_epoch = $quality_epoch
              AND sessions.session_kind = 'root'
              AND ({BuildTaskVisibilitySql("sessions", "titles")}) = 'user';
            """;
        AddParameter(command, "$provider", provider.Trim());
        AddParameter(command, "$official_source", officialSource.Trim());
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return new SessionTitleCoverageSnapshot(0, 0);
        }

        return new SessionTitleCoverageSnapshot(
            reader.GetInt64(0),
            reader.GetInt64(1));
    }

    public async Task UpsertOfficialSessionTitlesAsync(
        IReadOnlyList<SessionTitleMetadata> titles,
        string source,
        bool replaceSourceSnapshot = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        var normalized = titles
            .Select(NormalizeSessionTitle)
            .Where(static title => title is not null)
            .Select(static title => title!)
            .Where(
                title => string.Equals(
                    title.Source,
                    source,
                    StringComparison.Ordinal))
            .ToArray();

        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction =
            await connection.BeginTransactionAsync(cancellationToken);
        if (replaceSourceSnapshot)
        {
            // A startup rescan normally sees the exact snapshot already in
            // SQLite. Check the full keyed payload before clearing anything.
            await using var existing = connection.CreateCommand();
            existing.Transaction = (Microsoft.Data.Sqlite.SqliteTransaction)transaction;
            existing.CommandText = """
                SELECT provider, session_id, official_title, official_updated_at, official_line_ordinal
                FROM session_titles WHERE official_source = $source
                    OR (official_title IS NULL AND manual_alias IS NULL);
                """;
            AddParameter(existing, "$source", source);
            var expected = normalized.Select(t => (t.Provider, t.SessionId, t.Title,
                t.UpdatedAt.UtcDateTime.ToString("O"), t.LineOrdinal)).ToHashSet();
            var same = expected.Count == normalized.Length;
            await using (var r = await existing.ExecuteReaderAsync(cancellationToken))
                while (same && await r.ReadAsync(cancellationToken))
                    same = !r.IsDBNull(2) && !r.IsDBNull(3) && !r.IsDBNull(4)
                        && expected.Remove((r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt64(4)));
            if (same && expected.Count == 0)
            {
                await transaction.CommitAsync(cancellationToken);
                return;
            }
            await using var clear = connection.CreateCommand();
            clear.Transaction = (Microsoft.Data.Sqlite.SqliteTransaction)transaction;
            clear.CommandText =
                """
                UPDATE session_titles
                SET official_title = NULL,
                    official_source = NULL,
                    official_updated_at = NULL,
                    official_line_ordinal = NULL
                WHERE official_source = $source;
                """;
            AddParameter(clear, "$source", source);
            await clear.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var upsert = connection.CreateCommand();
        upsert.Transaction = (Microsoft.Data.Sqlite.SqliteTransaction)transaction;
        upsert.CommandText =
            """
            INSERT INTO session_titles (
                provider,
                session_id,
                official_title,
                official_source,
                official_updated_at,
                official_line_ordinal
            ) VALUES (
                $provider,
                $session_id,
                $official_title,
                $official_source,
                $official_updated_at,
                $official_line_ordinal
            )
            ON CONFLICT(provider, session_id) DO UPDATE SET
                official_title = excluded.official_title,
                official_source = excluded.official_source,
                official_updated_at = excluded.official_updated_at,
                official_line_ordinal = excluded.official_line_ordinal
            WHERE session_titles.official_updated_at IS NULL
               OR excluded.official_updated_at > session_titles.official_updated_at
               OR (
                    excluded.official_updated_at = session_titles.official_updated_at
                    AND excluded.official_line_ordinal
                        > COALESCE(session_titles.official_line_ordinal, -1)
               );
            """;
        AddParameter(upsert, "$provider", string.Empty);
        AddParameter(upsert, "$session_id", string.Empty);
        AddParameter(upsert, "$official_title", string.Empty);
        AddParameter(upsert, "$official_source", source);
        AddParameter(upsert, "$official_updated_at", string.Empty);
        AddParameter(upsert, "$official_line_ordinal", 0L);
        foreach (var title in normalized)
        {
            upsert.Parameters["$provider"].Value = title.Provider;
            upsert.Parameters["$session_id"].Value = title.SessionId;
            upsert.Parameters["$official_title"].Value = title.Title;
            upsert.Parameters["$official_source"].Value = title.Source;
            upsert.Parameters["$official_updated_at"].Value =
                title.UpdatedAt.UtcDateTime.ToString("O");
            upsert.Parameters["$official_line_ordinal"].Value = title.LineOrdinal;
            await upsert.ExecuteNonQueryAsync(cancellationToken);
        }

        if (replaceSourceSnapshot)
        {
            await using var prune = connection.CreateCommand();
            prune.Transaction = (Microsoft.Data.Sqlite.SqliteTransaction)transaction;
            prune.CommandText =
                """
                DELETE FROM session_titles
                WHERE official_title IS NULL
                  AND manual_alias IS NULL;
                """;
            await prune.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task SetSessionManualAliasAsync(
        string provider,
        string sessionId,
        string? displayAlias,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var alias = NormalizeStoredTitle(displayAlias);
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction =
            await connection.BeginTransactionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.Transaction = (Microsoft.Data.Sqlite.SqliteTransaction)transaction;
        if (alias is null)
        {
            command.CommandText =
                """
                UPDATE session_titles
                SET manual_alias = NULL,
                    manual_alias_updated_at = NULL
                WHERE provider = $provider
                  AND session_id = $session_id;
                DELETE FROM session_titles
                WHERE provider = $provider
                  AND session_id = $session_id
                  AND official_title IS NULL
                  AND manual_alias IS NULL;
                """;
        }
        else
        {
            command.CommandText =
                """
                INSERT INTO session_titles (
                    provider,
                    session_id,
                    manual_alias,
                    manual_alias_updated_at
                ) VALUES (
                    $provider,
                    $session_id,
                    $manual_alias,
                    $manual_alias_updated_at
                )
                ON CONFLICT(provider, session_id) DO UPDATE SET
                    manual_alias = excluded.manual_alias,
                    manual_alias_updated_at = excluded.manual_alias_updated_at;
                """;
            AddParameter(command, "$manual_alias", alias);
            AddParameter(
                command,
                "$manual_alias_updated_at",
                DateTimeOffset.UtcNow.UtcDateTime.ToString("O"));
        }

        AddParameter(command, "$provider", provider.Trim());
        AddParameter(command, "$session_id", sessionId.Trim());
        await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private static SessionTitleMetadata? NormalizeSessionTitle(
        SessionTitleMetadata title)
    {
        var provider = title.Provider?.Trim();
        var sessionId = title.SessionId?.Trim();
        var source = title.Source?.Trim();
        var normalizedTitle = NormalizeStoredTitle(title.Title);
        if (string.IsNullOrWhiteSpace(provider)
            || string.IsNullOrWhiteSpace(sessionId)
            || string.IsNullOrWhiteSpace(source)
            || normalizedTitle is null
            || title.LineOrdinal < 0)
        {
            return null;
        }

        return title with
        {
            Provider = provider,
            SessionId = sessionId,
            Source = source,
            Title = normalizedTitle,
            UpdatedAt = title.UpdatedAt.ToUniversalTime()
        };
    }

    private static string? NormalizeStoredTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        var normalized = string.Join(
            " ",
            title.Split(
                (char[]?)null,
                StringSplitOptions.RemoveEmptyEntries
                | StringSplitOptions.TrimEntries));
        if (normalized.Length == 0)
        {
            return null;
        }

        return normalized.Length <= MaximumStoredSessionTitleCharacters
            ? normalized
            : normalized[..MaximumStoredSessionTitleCharacters];
    }
}
