using Microsoft.Data.Sqlite;

namespace TokenScope.Core.ClaudeCode;

// A pre-v3 source collapsed the owners of all occurrences of a message in
// one file. A later owner for a DIFFERENT message cannot settle that conflict.
internal sealed class LegacyOwnerCheck
{
    private sealed class Claim(string nativeSession, string firstOwner)
    {
        private readonly HashSet<string> _foreign = new(StringComparer.Ordinal);
        private bool _ambiguous;

        public void Observe(ClaudeTranscriptRecord row, ClaudeTranscriptRecord? owner)
        {
            if (owner?.OwnerAccount is not { } account || string.IsNullOrEmpty(owner.SessionId) ||
                !string.Equals(row.SessionId, nativeSession, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(owner.SessionId, nativeSession, StringComparison.OrdinalIgnoreCase))
                _ambiguous = true;
            else
                _foreign.Add(account);
        }

        public bool Proven => !_ambiguous && _foreign.Count >= 2 && _foreign.Contains(firstOwner);
    }

    private readonly Dictionary<string, Claim> _claims = new(StringComparer.Ordinal);
    private ClaudeTranscriptRecord? _owner;
    public long Offset { get; private set; }
    public bool Complete { get; private set; }
    public void Add(string key, string session, string owner) => _claims[key] = new(session, owner);

    public void Inspect(IReadOnlyList<ClaudeTranscriptRecord> records, long through, bool complete)
    {
        foreach (var row in records)
        {
            if (row.Kind == ClaudeTranscriptKind.SessionOwner) _owner = row;
            else if (row.Kind == ClaudeTranscriptKind.Usage && row.MessageKey is { } key &&
                     _claims.TryGetValue(key, out var claim))
                claim.Observe(row, _owner);
        }
        Offset = through;
        Complete = complete;
    }

    public string[] VerifiedCopies() => Complete
        ? _claims.Where(x => x.Value.Proven).Select(x => x.Key).ToArray() : [];
}

public sealed partial class ClaudeCodeStore
{
    internal async Task<Dictionary<string, LegacyOwnerCheck>> LegacyOwnerChecksAsync(CancellationToken token)
    {
        var files = new Dictionary<string, LegacyOwnerCheck>(StringComparer.OrdinalIgnoreCase);
        await using var connection = await OpenAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT s.source_path, s.message_key, s.session_id, s.owner_account
            FROM cc_message_sources s
            JOIN cc_owner_segments o ON o.path=s.source_path AND o.seq=s.owner_seq
            WHERE s.owner_conflict<>0 AND s.owner_account IS NOT NULL
              AND NULLIF(s.session_id,'') <> NULLIF(o.session_id,'') COLLATE NOCASE
              AND NOT EXISTS (SELECT 1 FROM cc_replayed_sources r
                              WHERE r.message_key=s.message_key AND r.source_path=s.source_path);
            """;
        await using var rows = await command.ExecuteReaderAsync(token);
        while (await rows.ReadAsync(token))
        {
            var path = rows.GetString(0);
            if (!files.TryGetValue(path, out var check)) files[path] = check = new();
            check.Add(rows.GetString(1), rows.GetString(2), rows.GetString(3));
        }
        return files;
    }

    internal async Task RejectReplayedOwnersAsync(string path, LegacyOwnerCheck check, CancellationToken token)
    {
        var copies = check.VerifiedCopies();
        if (copies.Length == 0) return;
        await using var connection = await OpenAsync(token);
        await using var tx = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = tx;
        // Only the derived source projection changes. Retain the source,
        // owner segments, every observation and every previous decision.
        command.CommandText = """
            UPDATE cc_message_sources SET owner_rejected=1, owner_conflict=0,
                owner_account=NULL, owner_organization=NULL, owner_seq=0
            WHERE message_key=$key AND source_path=$path AND owner_conflict<>0;
            """;
        AddParameter(command, "$path", path);
        var key = command.Parameters.Add("$key", SqliteType.Text);
        foreach (var value in copies)
        {
            key.Value = value;
            await command.ExecuteNonQueryAsync(token);
        }
        await MarkAttributionDirtyAsync(connection, tx, copies, token);
        await tx.CommitAsync(token);
    }
}
