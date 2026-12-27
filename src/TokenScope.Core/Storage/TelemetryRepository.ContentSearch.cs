using System.Security;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Domain;

namespace TokenScope.Core.Storage;

public sealed partial class TelemetryRepository
{
    private const string CjkTrigramTable = "messages_cjk_trigram_fts";
    private const string CjkTrigramInsertTrigger = "messages_cjk_trigram_ai";
    private const string CjkTrigramDeleteTrigger = "messages_cjk_trigram_ad";
    private const string CjkTrigramUpdateTrigger = "messages_cjk_trigram_au";
    private const int CjkSearchCapabilityUnknown = 0;
    private const int CjkSearchCapabilityAvailable = 1;
    private const int CjkSearchCapabilitySlowPath = 2;

    private int _cjkSearchCapability;
    private string? _cjkSearchSlowPathReason;
    private DatabaseMaintenancePreflight? _cjkSearchPreflight;

    /// <summary>
    /// Reports the active search capability without exposing message content.
    /// A missing trigram tokenizer deliberately remains a bounded LIKE slow path;
    /// the existing Unicode FTS table is never replaced or modified.
    /// </summary>
    public async Task<ContentSearchCapability> GetContentSearchCapabilityAsync(
        CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _cjkSearchCapability) == CjkSearchCapabilityUnknown)
        {
            await using var connection = await OpenAsync(cancellationToken);
            if (await IsCjkTrigramIndexReadyAsync(connection, cancellationToken))
            {
                MarkCjkSearchAvailable();
            }
            else
            {
                MarkCjkSearchSlowPath("cjk_trigram_unavailable", preflight: null);
            }
        }

        return BuildContentSearchCapability();
    }

    private async Task EnsureCjkTrigramShadowIndexAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        if (await IsCjkTrigramIndexReadyAsync(connection, cancellationToken))
        {
            MarkCjkSearchAvailable();
            return;
        }

        await _maintenanceGate.WaitAsync(cancellationToken);
        try
        {
            if (await IsCjkTrigramIndexReadyAsync(connection, cancellationToken))
            {
                MarkCjkSearchAvailable();
                return;
            }

            var preflight = await GetMaintenancePreflightAsync(
                DatabaseMaintenanceOperations.CjkShadowIndex,
                cancellationToken);
            if (!preflight.IsReady)
            {
                MarkCjkSearchSlowPath("cjk_trigram_preflight_blocked", preflight);
                return;
            }

            try
            {
                await using var transaction = connection.BeginTransaction(deferred: false);
                await ExecuteCjkTrigramSchemaAsync(connection, transaction, cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                MarkCjkSearchAvailable();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (
                exception is SqliteException
                    or IOException
                    or UnauthorizedAccessException
                    or SecurityException)
            {
                // A SQLite build without the trigram tokenizer is expected on
                // some platforms. Preserve the normal FTS table and make the
                // slower, bounded LIKE path explicit in result metadata.
                MarkCjkSearchSlowPath("cjk_trigram_unavailable", preflight);
            }
        }
        finally
        {
            _maintenanceGate.Release();
        }
    }

    private static async Task ExecuteCjkTrigramSchemaAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            CREATE VIRTUAL TABLE IF NOT EXISTS {CjkTrigramTable} USING fts5(
                content,
                content='messages',
                content_rowid='rowid',
                tokenize='trigram'
            );

            CREATE TRIGGER IF NOT EXISTS {CjkTrigramInsertTrigger}
            AFTER INSERT ON messages BEGIN
                INSERT INTO {CjkTrigramTable}(rowid, content)
                VALUES (new.rowid, new.content);
            END;

            CREATE TRIGGER IF NOT EXISTS {CjkTrigramDeleteTrigger}
            AFTER DELETE ON messages BEGIN
                INSERT INTO {CjkTrigramTable}({CjkTrigramTable}, rowid, content)
                VALUES ('delete', old.rowid, old.content);
            END;

            CREATE TRIGGER IF NOT EXISTS {CjkTrigramUpdateTrigger}
            AFTER UPDATE ON messages BEGIN
                INSERT INTO {CjkTrigramTable}({CjkTrigramTable}, rowid, content)
                VALUES ('delete', old.rowid, old.content);
                INSERT INTO {CjkTrigramTable}(rowid, content)
                VALUES (new.rowid, new.content);
            END;

            INSERT INTO {CjkTrigramTable}({CjkTrigramTable}) VALUES ('rebuild');
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<bool> IsCjkTrigramIndexReadyAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT COUNT(*)
            FROM sqlite_master
            WHERE (type = 'table' AND name = $table)
               OR (type = 'trigger' AND name IN ($insert_trigger, $delete_trigger, $update_trigger));
            """;
        AddParameter(command, "$table", CjkTrigramTable);
        AddParameter(command, "$insert_trigger", CjkTrigramInsertTrigger);
        AddParameter(command, "$delete_trigger", CjkTrigramDeleteTrigger);
        AddParameter(command, "$update_trigger", CjkTrigramUpdateTrigger);
        var count = Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
        return count == 4;
    }

    private async Task<ContentSearchPlan> ResolveContentSearchPlanAsync(
        SqliteConnection connection,
        IReadOnlyList<string> terms,
        CancellationToken cancellationToken)
    {
        if (!terms.Any(ContainsCjkCharacter))
        {
            return ContentSearchPlan.NormalFts;
        }

        if (terms.Any(static term => term.EnumerateRunes().Count() < 3))
        {
            return new ContentSearchPlan(
                "cjk_like_slow_path",
                "CJK terms shorter than three characters search only a bounded recent-message candidate window.",
                FtsTable: null);
        }

        if (Volatile.Read(ref _cjkSearchCapability) == CjkSearchCapabilityUnknown)
        {
            if (await IsCjkTrigramIndexReadyAsync(connection, cancellationToken))
            {
                MarkCjkSearchAvailable();
            }
            else
            {
                MarkCjkSearchSlowPath("cjk_trigram_unavailable", preflight: null);
            }
        }

        if (Volatile.Read(ref _cjkSearchCapability) == CjkSearchCapabilityAvailable)
        {
            return new ContentSearchPlan(
                "cjk_trigram",
                "CJK substring search used the local trigram shadow index.",
                CjkTrigramTable);
        }

        var reason = Volatile.Read(ref _cjkSearchSlowPathReason)
            ?? "cjk_trigram_unavailable";
        return new ContentSearchPlan(
            "cjk_like_slow_path",
            "CJK trigram indexing is unavailable (" + reason + "); searched only a bounded recent-message candidate window.",
            FtsTable: null);
    }

    private ContentSearchCapability BuildContentSearchCapability()
    {
        var available = Volatile.Read(ref _cjkSearchCapability)
            == CjkSearchCapabilityAvailable;
        var reason = available ? null : Volatile.Read(ref _cjkSearchSlowPathReason);
        return new ContentSearchCapability(
            DateTimeOffset.UtcNow,
            available ? "available" : "slow_path",
            available,
            reason,
            available
                ? "CJK substring search uses a local trigram shadow index."
                : "CJK substring search is capped to a recent-message candidate window; normal FTS remains available.",
            _cjkSearchPreflight);
    }

    private void MarkCjkSearchAvailable()
    {
        _cjkSearchPreflight = null;
        Volatile.Write(ref _cjkSearchSlowPathReason, null);
        Volatile.Write(ref _cjkSearchCapability, CjkSearchCapabilityAvailable);
    }

    private void MarkCjkSearchSlowPath(
        string reason,
        DatabaseMaintenancePreflight? preflight)
    {
        _cjkSearchPreflight = preflight;
        Volatile.Write(ref _cjkSearchSlowPathReason, reason);
        Volatile.Write(ref _cjkSearchCapability, CjkSearchCapabilitySlowPath);
    }

    private static bool ContainsCjkCharacter(string value)
    {
        return value.EnumerateRunes().Any(
            static rune => rune.Value is >= 0x3400 and <= 0x4DBF
                or >= 0x4E00 and <= 0x9FFF
                or >= 0xF900 and <= 0xFAFF
                or >= 0x3040 and <= 0x30FF
                or >= 0xAC00 and <= 0xD7AF);
    }

    private sealed record ContentSearchPlan(
        string Mode,
        string? Notice,
        string? FtsTable)
    {
        public static ContentSearchPlan NormalFts { get; } =
            new("fts5", null, "messages_fts");

        public bool UsesLikeFallback => FtsTable is null;
    }
}
