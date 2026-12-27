using TokenScope.Core.Configuration;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace TokenScope.Core.ClaudeCode;

/// <summary>
/// The account a Claude Code config directory is signed in to, as hashes:
/// <see cref="Account"/> and <see cref="Organization"/> are truncated SHA-256
/// of the UUIDs (see <see cref="ClaudeCodeTranscriptParser.OwnerHash"/>),
/// <see cref="OrganizationType"/> is the plan kind (for example
/// "claude_max"). <see cref="Principals"/> counts the distinct accounts in
/// the current file and its backups. Nothing else is read out of the file:
/// no e-mail, name, organization name or credential.
/// </summary>
public sealed record ClaudeConfigIdentity(
    string? Account,
    string? Organization,
    string? OrganizationType,
    DateTimeOffset? FirstStartAt,
    int Principals,
    string? Issue)
{
    public static ClaudeConfigIdentity Unknown(string issue) => new(null, null, null, null, 0, issue);
}

public static class ClaudeConfigIdentityReader
{
    private const int MaximumFileBytes = 8 * 1024 * 1024;
    private const int MaximumBackups = 16;

    public static ClaudeConfigIdentity Read(string configDirectory, FixtureSources? fixture = null)
    {
        var current = Path.Combine(configDirectory, ".claude.json");
        if ((fixture is not null && !fixture.AllowsSourcePath(current)) || !File.Exists(current))
        {
            return ClaudeConfigIdentity.Unknown("没有 .claude.json");
        }

        var main = ReadOne(current, fixture);
        if (main is null)
        {
            return ClaudeConfigIdentity.Unknown(".claude.json 无法解析");
        }

        var accounts = new HashSet<string>(StringComparer.Ordinal);
        if (main.Value.Account is { } account)
        {
            accounts.Add(account);
        }

        var backups = Path.Combine(configDirectory, "backups");
        if ((fixture is null || fixture.AllowsSourcePath(backups)) && Directory.Exists(backups))
        {
            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(backups, ".claude.json.backup*")
                    .OrderByDescending(static path => path, StringComparer.Ordinal)
                    .Take(MaximumBackups)
                    .ToArray();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                files = [];
            }

            foreach (var backup in files)
            {
                if (ReadOne(backup, fixture) is { Account: { } previous })
                {
                    accounts.Add(previous);
                }
            }
        }

        return new ClaudeConfigIdentity(
            main.Value.Account,
            main.Value.Organization,
            main.Value.OrganizationType,
            main.Value.FirstStartAt,
            accounts.Count,
            main.Value.Account is null ? ".claude.json 中没有登录账户" : null);
    }

    private static (string? Account, string? Organization, string? OrganizationType, DateTimeOffset? FirstStartAt)? ReadOne(
        string path, FixtureSources? fixture)
    {
        byte[] bytes;
        try
        {
            using var stream = new FileStream(
                fixture?.RequireSourcePath(path) ?? path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > MaximumFileBytes)
            {
                return null;
            }

            bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        try
        {
            return Extract(bytes);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Walks the document and materializes only four values: the top-level
    /// <c>firstStartTime</c> and <c>oauthAccount.accountUuid</c>,
    /// <c>.organizationUuid</c> and <c>.organizationType</c>. Every other
    /// value is skipped unread.
    /// </summary>
    private static (string? Account, string? Organization, string? OrganizationType, DateTimeOffset? FirstStartAt) Extract(
        ReadOnlySpan<byte> json)
    {
        var start = json.StartsWith(Encoding.UTF8.Preamble) ? Encoding.UTF8.Preamble.Length : 0;
        var reader = new Utf8JsonReader(json[start..], new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip });
        string? account = null;
        string? organization = null;
        string? organizationType = null;
        DateTimeOffset? firstStart = null;
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            throw new JsonException("Expected an object.");
        }

        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (reader.ValueTextEquals("firstStartTime"u8))
            {
                reader.Read();
                if (reader.TokenType == JsonTokenType.String
                    && DateTimeOffset.TryParse(
                        reader.GetString(),
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                        out var parsed))
                {
                    firstStart = parsed;
                }
                else
                {
                    reader.Skip();
                }

                continue;
            }

            if (reader.ValueTextEquals("oauthAccount"u8))
            {
                reader.Read();
                if (reader.TokenType != JsonTokenType.StartObject)
                {
                    reader.Skip();
                    continue;
                }

                while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
                {
                    if (reader.ValueTextEquals("accountUuid"u8))
                    {
                        reader.Read();
                        account = reader.TokenType == JsonTokenType.String
                            ? ClaudeCodeTranscriptParser.OwnerHash(reader.GetString())
                            : account;
                    }
                    else if (reader.ValueTextEquals("organizationUuid"u8))
                    {
                        reader.Read();
                        organization = reader.TokenType == JsonTokenType.String
                            ? ClaudeCodeTranscriptParser.OwnerHash(reader.GetString())
                            : organization;
                    }
                    else if (reader.ValueTextEquals("organizationType"u8))
                    {
                        reader.Read();
                        var value = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
                        organizationType = value is { Length: > 0 and <= 64 }
                                           && value.All(static c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')
                            ? value
                            : organizationType;
                    }
                    else
                    {
                        reader.Read();
                        reader.Skip();
                    }
                }

                continue;
            }

            reader.Read();
            reader.Skip();
        }

        return (account, organization, organizationType, firstStart);
    }
}
